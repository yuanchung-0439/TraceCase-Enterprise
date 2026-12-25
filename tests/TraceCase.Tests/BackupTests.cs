using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Audit;
using TraceCase.Core.Documents;
using TraceCase.Core.Security;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>Each test has its own buckets, because a backup covers everything that is stored.</summary>
public class BackupTests(Fixture fixture) : PipelineTest(fixture), IDisposable
{
    readonly string folder = System.IO.Directory.CreateTempSubdirectory("backup-").FullName;
    readonly string server = Guid.NewGuid().ToString("n")[..12], other = Guid.NewGuid().ToString("n")[..12];
    static readonly string[] Places = [.. Enum.GetNames<Zone>(), "Audit"];

    Dictionary<string, string?> Buckets(string name) => new(Fixture.StorageSettings.Concat(
        Places.Select(p => KeyValuePair.Create(p == "Audit" ? "Storage:Audit:Bucket" : $"Storage:Zones:{p}:Bucket", (string?)$"t{name}-{p.ToLowerInvariant()}"))));

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        foreach (var (key, value) in Buckets(server)) builder.UseSetting(key, value);
        builder.UseSetting("Backup:Expected", "true");
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Main.Services.GetRequiredService<ObjectStore>().CreateBuckets();
        // The daily copy of the database is made by another service. Here its mark is enough.
        System.IO.Directory.CreateDirectory(Path.Combine(folder, "base"));
        File.WriteAllText(Path.Combine(folder, "base", "last"), "20261225T000000Z");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "base", "last"), Clock.GetUtcNow().UtcDateTime);
    }

    public void Dispose() => System.IO.Directory.Delete(folder, true);

    static byte[] Bytes => Encoding.UTF8.GetBytes(Guid.NewGuid().ToString());
    ObjectStore Here => Main.Services.GetRequiredService<ObjectStore>();

    async Task<T> With<T>(Func<Backup, Task<T>> work)
    {
        await using var scope = Main.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<Backup>());
    }

    Task<BackupReport> Run() => With(b => b.Run(folder));

    /// <summary>A new server with empty buckets, filled from the backup.</summary>
    async Task<(ObjectStore Store, IReadOnlyList<string> Problems)> Restore()
    {
        var store = new ObjectStore(new ConfigurationBuilder().AddInMemoryCollection(Buckets(other)).Build());
        await store.CreateBuckets();
        await using var scope = Main.Services.CreateAsyncScope();
        var backup = ActivatorUtilities.CreateInstance<Backup>(scope.ServiceProvider, store);
        await backup.Restore(folder);
        return (store, await backup.Check());
    }

    string[] Kept(string sub) => System.IO.Directory.Exists(Path.Combine(folder, sub))
        ? [.. System.IO.Directory.GetFiles(Path.Combine(folder, sub), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Path.Combine(folder, sub), f).Replace('\\', '/'))] : [];

    [Fact]
    public async Task Everything_can_be_put_back_on_a_new_server()
    {
        var (_, version) = await Publish("計畫.txt", Bytes, Level.L3);
        await Here.PutLocked("seals/2026-12-25.json", "{}"u8.ToArray(), Clock.GetUtcNow().AddDays(30));
        Assert.Equal(2, (await Run()).Copied);
        var (store, problems) = await Restore();
        Assert.Empty(problems);
        var stored = await Version(version);
        await using (await store.Open(Zone.L3, stored.ObjectKey!)) { }
        // Evidence stays under its lock on the new server.
        Assert.Equal("{}", Encoding.UTF8.GetString(Assert.Single(await store.Locked("seals/")).Content));
        var settings = Buckets(other);
        using var client = new AmazonS3Client(new BasicAWSCredentials(settings["Storage:AccessKey"], settings["Storage:SecretKey"]), new AmazonS3Config { ServiceURL = settings["Storage:Endpoint"], ForcePathStyle = true });
        var sealed_ = (await client.ListVersionsAsync(settings["Storage:Audit:Bucket"])).Versions.Single();
        await Assert.ThrowsAsync<AmazonS3Exception>(() => client.DeleteObjectAsync(sealed_.BucketName, sealed_.Key, sealed_.VersionId));
    }

    [Fact]
    public async Task The_next_backup_copies_only_what_is_new_and_keeps_what_is_gone()
    {
        var (_, first) = await Publish("計畫.txt", Bytes);
        await Run();
        Assert.Equal(0, (await Run()).Copied);
        await Publish("第二份.txt", Bytes);
        var key = (await Version(first)).ObjectKey!;
        await Here.Delete(Zone.L2, key);
        var report = await Run();
        Assert.Equal((1, 1), (report.Copied, report.Gone));
        Assert.Contains($"{report.Point}/L2/{key}", Kept("gone"));
        Assert.DoesNotContain("L2/" + key, Kept("objects"));
        // What is gone here ends in the backup too, once its time is over.
        Clock.Offset += TimeSpan.FromDays(34);
        Assert.Equal(0, (await Run()).Purged);
        Clock.Offset += TimeSpan.FromDays(2);
        Assert.Equal(1, (await Run()).Purged);
        Assert.Empty(Kept("gone"));
    }

    [Fact]
    public async Task A_file_that_moved_during_the_backup_is_found_again()
    {
        var (_, version) = await Publish("計畫.txt", Bytes);
        await Run();
        // The database copy ends at the restore point. Whatever goes after it is still in there.
        await Here.Delete(Zone.L2, (await Version(version)).ObjectKey!);
        await Run();
        Assert.Empty((await Restore()).Problems);
    }

    [Fact]
    public async Task A_backup_that_was_cut_short_hides_nothing_from_the_one_before()
    {
        var (_, version) = await Publish("計畫.txt", Bytes);
        await Run();
        await Here.Delete(Zone.L2, (await Version(version)).ObjectKey!);
        // The server dies before the report is written, twice.
        var partial = Path.Combine(folder, "objects", "last.json.partial");
        System.IO.Directory.CreateDirectory(partial);
        for (var i = 0; i < 2; i++) await Assert.ThrowsAnyAsync<Exception>(Run);
        System.IO.Directory.Delete(partial);
        Assert.Empty((await Restore()).Problems);
    }

    [Fact]
    public async Task Work_in_the_online_editor_is_checked_too()
    {
        var (document, version) = await Publish("計畫.txt", Bytes);
        await Sql($"insert into edit_sessions (id, document_id, base_version_id, state, working_key, working_sha256, working_size, saved_at, warned) values (gen_random_uuid(), '{document}', '{version}', 0, 'edits/a/b', 'x', 5, now(), false)");
        Assert.Contains("線上編輯", Assert.Single(await With(b => b.Check())));
    }

    [Fact]
    public async Task What_is_missing_or_changed_is_named()
    {
        var (_, missing) = await Publish("不見了.txt", Bytes);
        var (_, changed) = await Publish("改過了.txt", Bytes);
        await Publish("正常.txt", Bytes);
        await Here.Delete(Zone.L2, (await Version(missing)).ObjectKey!);
        await Here.Write(Zone.L2, (await Version(changed)).ObjectKey!, new MemoryStream(Bytes));
        var problems = await With(b => b.Check());
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("不見了.txt") && p.Contains("第 1 版") && p.Contains("找不到"));
        Assert.Contains(problems, p => p.Contains("改過了.txt") && p.Contains("不符"));
    }

    [Fact]
    public async Task A_destroyed_document_does_not_come_back()
    {
        var (document, version) = await Publish("要銷毀.txt", Bytes);
        var key = (await Version(version)).ObjectKey!;
        await Run();
        await Here.Delete(Zone.L2, key);
        await Sql($"update versions set object_key = null where id = '{version}'; update documents set destroyed_at = now(), deleted_at = now() where id = '{document}'");
        await Run();
        Assert.Contains(Kept("gone"), f => f.EndsWith(key)); // Only until its time is over.
        var (store, problems) = await Restore();
        Assert.Empty(problems);
        foreach (var zone in Enum.GetValues<Zone>()) Assert.Empty(await store.List(zone, key));
    }

    [Fact]
    public async Task Evidence_from_after_the_restore_point_stays_out()
    {
        await Run();
        // The restored log ends earlier, so this summary would look like proof that events are missing.
        await Here.PutLocked("seals/2026-12-26.json", "{}"u8.ToArray(), Clock.GetUtcNow().AddDays(30));
        var early = Clock.GetUtcNow().AddMinutes(-5);
        await Run();
        var last = Path.Combine(folder, "objects", "last.json");
        File.WriteAllText(last, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(last), "\"startedAt\":\"[^\"]+\"", $"\"startedAt\":\"{early:O}\""));
        Assert.Empty(await (await Restore()).Store.Locked("seals/"));
    }

    [Fact]
    public async Task Without_a_recent_backup_somebody_is_told_once()
    {
        async Task Look()
        {
            await using var scope = Main.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Alerts>().Run();
        }
        async Task<int> Cases()
        {
            await using var db = Db();
            return await db.SecurityCases.CountAsync(c => c.Kind == CaseKind.BackupLate);
        }
        await Run();
        await Look();
        Assert.Equal(0, await Cases());
        Clock.Offset += TimeSpan.FromMinutes(61);
        await Look();
        await Look();
        Assert.Equal(1, await Cases());
    }

    [Fact]
    public async Task A_server_that_just_started_waits_for_its_first_backup()
    {
        async Task<int> Cases()
        {
            await using var scope = Main.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Alerts>().Run();
            await using var db = Db();
            return await db.SecurityCases.CountAsync(c => c.Kind == CaseKind.BackupLate);
        }
        Assert.Equal(0, await Cases());
        Clock.Offset += TimeSpan.FromMinutes(61);
        Assert.Equal(1, await Cases());
    }

    [Fact]
    public async Task A_backup_without_a_database_copy_does_not_count()
    {
        File.Delete(Path.Combine(folder, "base", "last"));
        Assert.NotNull((await Run()).Problem);
        await using var db = Db();
        Assert.NotNull((await db.BackupRuns.SingleAsync()).Problem);
    }

    [Fact]
    public async Task A_server_that_holds_files_is_never_filled()
    {
        await Publish("計畫.txt", Bytes);
        await Run();
        Assert.Equal("not_empty", (await Assert.ThrowsAsync<TraceCase.Core.Fault>(() => With(b => b.Restore(folder)))).Code);
    }

    [Fact]
    public async Task A_folder_without_a_finished_backup_is_refused()
    {
        Assert.Equal("no_backup", (await Assert.ThrowsAsync<TraceCase.Core.Fault>(() => Restore())).Code);
    }
}
