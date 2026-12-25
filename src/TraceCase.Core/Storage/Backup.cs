using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;

namespace TraceCase.Core.Storage;

using Directory = System.IO.Directory;

/// <summary>One attempt. The servers read this to notice that backups have stopped.</summary>
public sealed class BackupRun
{
    public long Id { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Problem { get; set; }
}

/// <summary>Point is the name in the database log that belongs to these files. A restore stops the database there.</summary>
public sealed record BackupReport(string Point, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, int Copied, long Bytes, int Gone, int Purged, string? Problem);

/// <summary>
/// Copies every stored file into a folder, beside the database log that PostgreSQL writes there itself. Files that
/// are gone here stay in the backup for BackupDays, then they end there too.
/// shortcut: holds the name of every file in memory, about 1 GB for five million documents. Split by first letter above that.
/// </summary>
public sealed class Backup(TraceDb db, ObjectStore objects, TimeProvider clock, IConfiguration configuration)
{
    /// <summary>Copying many small files is mostly waiting.</summary>
    const int Together = 16;
    static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public async Task<BackupReport> Run(string folder, CancellationToken stop = default)
    {
        var started = clock.GetUtcNow();
        var run = new BackupRun { StartedAt = started };
        db.BackupRuns.Add(run);
        await db.SaveChangesAsync(stop);
        try
        {
            var point = $"tracecase-{started:yyyyMMdd'T'HHmmssfff'Z'}";
            await Mark(folder, point, stop);
            var (copied, bytes, gone) = (0, 0L, 0);
            foreach (var place in ObjectStore.Places)
            {
                HashSet<string> listed = [];
                List<StoredObject> wanted = [];
                await foreach (var one in objects.All(place, stop))
                    // The first of each name counts for evidence, whatever was put on top of it later.
                    if (listed.Add(one.Key) && Differs(PathOf(folder, "objects", place, one.Key), one, place)) wanted.Add(one);
                await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = stop }, async (one, token) =>
                {
                    var target = PathOf(folder, "objects", place, one.Key);
                    if (File.Exists(target)) MoveAway(target, PathOf(folder, "gone", point, place, one.Key));
                    if (!await Fetch(place, one, target, token)) return; // Deleted since it was listed.
                    Interlocked.Increment(ref copied);
                    Interlocked.Add(ref bytes, one.Size);
                });
                if (place == ObjectStore.Audit) continue; // Nothing ever leaves it.
                var root = Path.Combine(folder, "objects", place);
                if (Directory.Exists(root))
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList())
                    {
                        var key = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                        if (listed.Contains(key)) continue;
                        MoveAway(file, PathOf(folder, "gone", point, place, key));
                        gone++;
                    }
            }
            var purged = Purge(folder, started);
            var problem = File.Exists(Path.Combine(folder, "base", "last")) && File.GetLastWriteTimeUtc(Path.Combine(folder, "base", "last")) > started.UtcDateTime.AddHours(-48)
                ? null : "沒有兩天內的資料庫完整備份。";
            var report = new BackupReport(point, started, clock.GetUtcNow(), copied, bytes, gone, purged, problem);
            var last = Path.Combine(folder, "objects", "last.json");
            Directory.CreateDirectory(Path.GetDirectoryName(last)!);
            await File.WriteAllTextAsync(last + ".partial", JsonSerializer.Serialize(report, Json), stop);
            File.Move(last + ".partial", last, true);
            (run.FinishedAt, run.Problem) = (report.FinishedAt, problem);
            await db.SaveChangesAsync(stop);
            await db.BackupRuns.Where(r => r.StartedAt < started.AddDays(-Days)).ExecuteDeleteAsync(stop);
            return report;
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            await db.BackupRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(r => r.SetProperty(x => x.Problem, e.GetType().Name), CancellationToken.None);
            throw;
        }
    }

    int Days => configuration.GetValue("Governance:BackupDays", 35);

    /// <summary>Names this moment in the database log and waits until that part of the log is in the backup.</summary>
    async Task Mark(string folder, string point, CancellationToken stop)
    {
        var file = (await db.Database.SqlQuery<string>($"""select pg_walfile_name(pg_create_restore_point({point})) as "Value" """).ToListAsync(stop)).Single();
        if ((await db.Database.SqlQuery<string>($"""select current_setting('archive_mode') as "Value" """).ToListAsync(stop)).Single() == "off") return;
        await db.Database.ExecuteSqlAsync($"select pg_switch_wal()", stop);
        for (var i = 0; !File.Exists(Path.Combine(folder, "wal", file + ".gz")); i++)
        {
            if (i == 120) throw new IOException($"PostgreSQL did not archive {file} within two minutes.");
            await Task.Delay(1000, stop);
        }
    }

    static bool Differs(string file, StoredObject one, string place)
    {
        var here = new FileInfo(file);
        return !here.Exists || place != ObjectStore.Audit && (here.Length != one.Size || here.LastWriteTimeUtc != Second(one.ModifiedAt));
    }

    static DateTime Second(DateTimeOffset at) => at.UtcDateTime.AddTicks(-(at.UtcTicks % TimeSpan.TicksPerSecond));

    async Task<bool> Fetch(string place, StoredObject one, string target, CancellationToken stop)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var partial = target + ".partial";
        try
        {
            await using (var content = await objects.Open(place, one, stop))
            await using (var file = File.Create(partial))
            {
                await content.CopyToAsync(file, stop);
                file.Flush(flushToDisk: true);
                if (file.Length != one.Size) throw new IOException($"{place}/{one.Key} ended early.");
            }
        }
        catch (ObjectMissing) { return false; }
        File.SetLastWriteTimeUtc(partial, Second(one.ModifiedAt));
        File.Move(partial, target, true);
        return true;
    }

    static void MoveAway(string file, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(file, target, true);
    }

    int Purge(string folder, DateTimeOffset now)
    {
        var (root, purged) = (Path.Combine(folder, "gone"), 0);
        if (!Directory.Exists(root)) return 0;
        var oldest = $"tracecase-{now.AddDays(-Days):yyyyMMdd'T'HHmmssfff'Z'}";
        foreach (var old in Directory.GetDirectories(root).Where(d => string.CompareOrdinal(Path.GetFileName(d), oldest) < 0))
        {
            purged += Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories).Count();
            Directory.Delete(old, true);
        }
        return purged;
    }

    static string PathOf(params string[] parts) =>
        parts[^1].Split('/').Any(s => s is "" or "." or "..") ? throw new IOException($"The name {parts[^1]} cannot be kept in a folder.") : Path.Combine(parts);

    public static BackupReport Last(string folder)
    {
        var file = Path.Combine(folder, "objects", "last.json");
        return File.Exists(file) ? JsonSerializer.Deserialize<BackupReport>(File.ReadAllText(file), Json)! : throw new Fault("no_backup", "這個資料夾沒有完成過的備份。", 422);
    }

    /// <summary>Fills an empty server. The database must already stand at the restore point of the last backup.</summary>
    public async Task<int> Restore(string folder, CancellationToken stop = default)
    {
        var (last, now, restored) = (Last(folder), clock.GetUtcNow(), 0);
        foreach (var place in ObjectStore.Places)
            await foreach (var _ in objects.All(place, stop)) throw new Fault("not_empty", "這個儲存區已經有檔案。復原只能用在全新的伺服器，以免蓋掉現有的內容。");
        foreach (var place in ObjectStore.Places)
        {
            // What left during this backup is still named in the database.
            foreach (var root in new[] { Path.Combine(folder, "objects", place), Path.Combine(folder, "gone", last.Point, place) }.Where(Directory.Exists))
                await Parallel.ForEachAsync(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".partial")), new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = stop }, async (file, token) =>
                {
                    var key = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (place == ObjectStore.Audit)
                    {
                        var made = File.GetLastWriteTimeUtc(file);
                        if (made > last.StartedAt) return; // The restored log ends before it.
                        var until = new DateTimeOffset(made).AddDays(configuration.GetValue("Audit:LockDays", 2555));
                        await objects.PutLocked(key, await File.ReadAllBytesAsync(file, token), until > now.AddDays(1) ? until : now.AddDays(1), token);
                    }
                    else
                    {
                        await using var content = File.OpenRead(file);
                        await objects.Write(Enum.Parse<Zone>(place), key, content, token);
                    }
                    Interlocked.Increment(ref restored);
                });
        }
        // The last backup may still hold files of a document that was destroyed shortly before.
        foreach (var destroyed in await db.Documents.Where(d => d.DestroyedAt != null).Select(d => d.Id).ToListAsync(stop)) await Destruction.Erase(db, objects, destroyed, stop);
        return restored;
    }

    /// <summary>Reads every file that the database names and says which one is missing or different.</summary>
    public async Task<IReadOnlyList<string>> Check(CancellationToken stop = default)
    {
        var files = await db.Versions.AsNoTracking().Where(v => v.ObjectKey != null && v.Document.DestroyedAt == null)
            .Select(v => new { Version = v, v.Document.Name }).ToListAsync(stop);
        var signed = await db.Renditions.AsNoTracking().Where(r => r.SignedKey != null && r.SignedSha256 != null && db.Documents.Any(d => d.DestroyedAt == null && db.Versions.Any(v => v.Id == r.VersionId && v.DocumentId == d.Id)))
            .Join(db.Versions, r => r.VersionId, v => v.Id, (r, v) => new { File = r, Version = v, v.Document.Name }).ToListAsync(stop);
        IEnumerable<(string Name, string Text, Zone Zone, string Key, string? Sha256)> all = files.Select(f => (f.Name, Text: $"第 {f.Version.Number} 版", f.Version.Zone, Key: f.Version.ObjectKey!, f.Version.Sha256))
            .Concat(signed.Select(s => (s.Name, $"第 {s.Version.Number} 版的簽章檔", s.Version.Zone, s.File.SignedKey!, (string?)s.File.SignedSha256)))
            .Concat(signed.Where(s => s.File.LongTermAt != null).Select(s => (s.Name, $"第 {s.Version.Number} 版的長期簽章檔", s.Version.Zone, s.File.ExtendedKey!, s.File.ExtendedSha256)));
        ConcurrentBag<string> problems = [];
        await Parallel.ForEachAsync(all, new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = stop }, async (file, token) =>
        {
            try
            {
                await using var content = await objects.Open(file.Zone, file.Key, token);
                var found = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, token));
                if (file.Sha256 is not null && found != file.Sha256) problems.Add($"「{file.Name}」{file.Text}的內容和紀錄不符。");
            }
            catch (ObjectMissing) { problems.Add($"「{file.Name}」{file.Text}找不到檔案。"); }
        });
        return [.. problems.Order(StringComparer.Ordinal)];
    }
}
