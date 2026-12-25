using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;

namespace TraceCase.Core.Storage;

using Directory = System.IO.Directory;
using Version = TraceCase.Core.Documents.Version;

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
/// shortcut: remembers 16 bytes of every name in one place, so its 2 GB container ends at about 20 million files per level. Give it more with BACKUP_MEMORY.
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
                HashSet<UInt128> listed = [];
                async IAsyncEnumerable<StoredObject> Wanted()
                {
                    await foreach (var one in objects.All(place, stop))
                        // The first of each name counts for evidence, whatever was put on top of it later.
                        if (listed.Add(Short(one.Key)) && Differs(PathOf(folder, "objects", place, one.Key), one, place)) yield return one;
                }
                await Parallel.ForEachAsync(Wanted(), new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = stop }, async (one, token) =>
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
                    foreach (var key in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => KeyOf(root, f)).Where(k => !listed.Contains(Short(k))).ToList())
                    {
                        MoveAway(PathOf(root, key), PathOf(folder, "gone", point, place, key));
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

    static UInt128 Short(string key) => BinaryPrimitives.ReadUInt128BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    static string KeyOf(string root, string file) => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');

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
        var gone = Path.Combine(folder, "gone");
        List<string> left = Directory.Exists(gone) ? [.. Directory.GetDirectories(gone).Where(d => string.CompareOrdinal(Path.GetFileName(d), last.Point) >= 0).OrderDescending(StringComparer.Ordinal)] : [];
        foreach (var place in ObjectStore.Places)
        {
            // What left during this backup, or during later ones that never finished, is still named in the database. The oldest copy is written last.
            foreach (var root in left.Prepend(Path.Combine(folder, "objects")).Select(f => Path.Combine(f, place)).Where(Directory.Exists))
                await Parallel.ForEachAsync(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".partial")), new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = stop }, async (file, token) =>
                {
                    var key = KeyOf(root, file);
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

    sealed record Named(string Name, string Text, Zone Zone, string Key, string? Sha256);

    /// <summary>Every file that the database names, read row by row because there can be millions.</summary>
    async IAsyncEnumerable<Named> Files([EnumeratorCancellation] CancellationToken stop)
    {
        var versions = db.Versions.AsNoTracking().Where(v => v.Document.DestroyedAt == null);
        await foreach (var v in versions.Where(v => v.ObjectKey != null).Select(v => new { v.Document.Name, v.Number, v.Safety, v.Level, v.ObjectKey, v.Sha256 }).AsAsyncEnumerable().WithCancellation(stop))
            yield return new(v.Name, $"第 {v.Number} 版", Version.ZoneOf(v.Safety, v.Level), v.ObjectKey!, v.Sha256);
        await foreach (var x in db.Renditions.AsNoTracking().Join(versions, r => r.VersionId, v => v.Id, (r, v) => new { File = r, v.Document.Name, v.Number, v.Safety, v.Level })
            .Where(x => x.File.SignedKey != null || db.Approvals.Any(a => a.Id == x.File.ApprovalId && (a.State == ApprovalState.Open || a.State == ApprovalState.Signing))).AsAsyncEnumerable().WithCancellation(stop))
        {
            var zone = Version.ZoneOf(x.Safety, x.Level);
            if (x.File.SignedKey is null) yield return new(x.Name, $"第 {x.Number} 版送簽的定稿", zone, x.File.Key("rendition.pdf"), x.File.Sha256);
            else if (x.File.SignedSha256 is not null) yield return new(x.Name, $"第 {x.Number} 版的簽章檔", zone, x.File.SignedKey, x.File.SignedSha256);
            if (x.File.LongTermAt is not null) yield return new(x.Name, $"第 {x.Number} 版的長期簽章檔", zone, x.File.ExtendedKey!, x.File.ExtendedSha256);
        }
        await foreach (var x in db.Approvals.AsNoTracking().Where(a => a.State == ApprovalState.Signing).Join(versions, a => a.VersionId, v => v.Id, (a, v) => new { a, v })
            .SelectMany(x => x.a.Signatures.Where(s => s.CheckKey != null || s.Key != null), (x, s) => new { x.v.Document.Name, x.v.Number, x.v.Safety, x.v.Level, Key = s.CheckKey ?? s.Key, s.Sha256 }).AsAsyncEnumerable().WithCancellation(stop))
            yield return new(x.Name, $"第 {x.Number} 版的個人簽署檔", Version.ZoneOf(x.Safety, x.Level), x.Key!, x.Sha256);
        await foreach (var x in db.EditSessions.AsNoTracking().Where(e => e.WorkingKey != null).Join(db.Documents.Where(d => d.DestroyedAt == null), e => e.DocumentId, d => d.Id, (e, d) => new { d.Name, e.WorkingKey, e.WorkingSha256 }).AsAsyncEnumerable().WithCancellation(stop))
            yield return new(x.Name, "還沒成為新版本的線上編輯內容", Zone.Q, x.WorkingKey!, x.WorkingSha256);
    }

    /// <summary>Reads every file that the database names and says which one is missing or different.</summary>
    public async Task<IReadOnlyList<string>> Check(CancellationToken stop = default)
    {
        ConcurrentBag<string> problems = [];
        await Parallel.ForEachAsync(Files(stop), new ParallelOptions { MaxDegreeOfParallelism = Together, CancellationToken = stop }, async (file, token) =>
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
