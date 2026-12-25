using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Import;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>What the old platform hands over: two people in one department and three documents.</summary>
public class ImportTests(Fixture fixture) : PipelineTest(fixture), IDisposable
{
    readonly string root = System.IO.Directory.CreateTempSubdirectory("import-").FullName;
    readonly List<object> people = [], departments = [], documents = [], events = [], receipts = [], skipped = [];
    readonly Dictionary<string, byte[]> files = [];

    public void Dispose() => System.IO.Directory.Delete(root, true);

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        departments.Add(new { code = "eng", name = "研發部" });
        people.Add(new { login = "Amy", name = "王小美", unit = "eng", role = "manager", active = true, subject = (object?)null });
        people.Add(new { login = "ben", name = "陳大文", unit = "eng", role = "employee", active = true, subject = new { issuer = "https://idp.test", sub = "u-2" } });
        people.Add(new { login = "cat", name = "林離職", unit = (string?)"eng", role = "employee", active = false, subject = (object?)null });
        Document(1, "Amy", "計畫.txt", ["Amy", "ben"], folder: "專案/甲", contents: ["第一版", "第二版"]);
        Document(2, "ben", "舊稿.txt", ["ben"], trashed: true);
        Document(3, "cat", "交接.txt", ["cat"], locked: true, level: "L3");
        for (var i = 1; i <= 3; i++)
            events.Add(new { log = "documents", id = i, at = $"2026-03-0{i}T01:02:03+00:00", actor = "Amy", kind = "upload", doc = i, version = 1, ticket = (int?)null, bytes = 9, reason = (string?)null });
        events.Add(new { log = "organization", id = 1, at = "2026-02-01T00:00:00+00:00", actor = "owner", action = "member.create", target = "Amy", details = new { role = "manager" } });
    }

    void Document(int id, string owner, string name, string[] readers, string folder = "", bool trashed = false, bool locked = false, string level = "L2", string[]? contents = null, bool opaque = false) =>
        documents.Add(new
        {
            id, owner, name, folder, locked, trashed, readers, version = (contents ?? ["內容 " + id]).Length,
            versions = (contents ?? ["內容 " + id]).Select((text, i) =>
            {
                var body = Encoding.UTF8.GetBytes(text);
                var sha256 = Convert.ToHexStringLower(SHA256.HashData(body));
                files[sha256] = body;
                return new { number = i + 1, sha256, size = body.Length, level, opaque, at = $"2026-0{i + 3}-01T08:00:00+08:00", findings = new { level, fields = new Dictionary<string, int> { ["電話"] = 2 }, method = "rules", antivirus = "clean" } };
            }).ToList(),
        });

    /// <summary>Writes the package the way enterprise/export.py does and returns its folder and digest.</summary>
    (string Folder, string Digest) Pack()
    {
        var folder = Path.Combine(root, Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(Path.Combine(folder, "files"));
        foreach (var (name, body) in files) File.WriteAllBytes(Path.Combine(folder, "files", name), body);
        void Lines(string name, List<object> rows) => File.WriteAllLines(Path.Combine(folder, name), rows.Select(r => JsonSerializer.Serialize(r)));
        Lines("people.jsonl", people); Lines("departments.jsonl", departments); Lines("documents.jsonl", documents);
        Lines("events.jsonl", events); Lines("receipts.jsonl", receipts); Lines("skipped.jsonl", skipped);
        File.WriteAllText(Path.Combine(folder, "left.json"), """{"shares":1}""");
        File.WriteAllBytes(Path.Combine(folder, "signing.pub"), new byte[32]);
        var payload = new
        {
            schema = "tracecase-export/1", at = "2026-12-01T00:00:00+00:00", last_event = 3, counts = new { documents = documents.Count },
            files = System.IO.Directory.GetFiles(folder).ToDictionary(f => Path.GetFileName(f), f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f)))),
        };
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new { payload, signature = "x" });
        File.WriteAllBytes(Path.Combine(folder, "manifest.json"), manifest);
        return (folder, Convert.ToHexStringLower(SHA256.HashData(manifest)));
    }

    async Task<ImportResult> Import((string Folder, string Digest) package, bool dryRun = false, string[]? samePeople = null, string[]? sameDepartments = null, string actor = "admin")
    {
        await using var scope = Main.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<Importer>().Run(package.Folder, package.Digest, actor, dryRun, samePeople, sameDepartments);
    }

    async Task<CheckResult> Check((string Folder, string Digest) package)
    {
        await using var scope = Main.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ImportCheck>().Run(package.Folder, package.Digest);
    }

    [Fact]
    public async Task Everything_arrives_with_the_same_digest()
    {
        var package = Pack();
        var result = await Import(package);
        Assert.Empty(result.Problems);
        Assert.Equal(3, result.Documents);
        await using var db = Db();
        var plan = await db.Documents.SingleAsync(d => d.Name == "計畫.txt");
        var amy = await db.People.Include(p => p.Positions).ThenInclude(p => p.Department).SingleAsync(p => p.Login == "amy");
        Assert.Equal(("王小美", "ENG", true), (amy.Name, amy.Positions.Single().Department.Code, amy.Positions.Single().IsManager));
        Assert.Equal(Duty.None, amy.Duties);
        Assert.Equal((amy.Id, 2, Level.L2), (plan.ResponsibleId, plan.CurrentVersion, plan.Level));
        Assert.Equal(amy.Id, (await db.Spaces.SingleAsync(s => s.Id == plan.SpaceId)).OwnerId);
        var inner = await db.Folders.SingleAsync(f => f.Id == plan.FolderId);
        Assert.Equal(("甲", "專案"), (inner.Name, (await db.Folders.SingleAsync(f => f.Id == inner.ParentId)).Name));
        var versions = await db.Versions.Where(v => v.DocumentId == plan.Id).OrderBy(v => v.Number).ToListAsync();
        Assert.Equal([new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)], versions.Select(v => v.CreatedAt));
        foreach (var v in versions)
        {
            Assert.Equal(Safety.Available, v.Safety);
            await using var content = await Fixture.Objects.Open(Zone.L2, v.ObjectKey!);
            Assert.Equal(v.Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(content)));
            Assert.Equal(2, v.Findings!.Deserialize<InspectResult>(Contract.Json)!.Fields["電話"]);
        }
        Assert.NotNull((await db.Documents.SingleAsync(d => d.Name == "舊稿.txt")).DeletedAt);
        var locked = await db.Documents.SingleAsync(d => d.Name == "交接.txt");
        Assert.NotNull(locked.ArchivedAt);
        // Nobody can look after the documents of someone who left, so their manager is asked.
        Assert.Equal(locked.ResponsibleId, (await db.Handovers.SingleAsync()).PersonId);
        Assert.Equal(4, await db.Jobs.CountAsync(j => j.Kind == JobKind.Preview && j.Bulk));
        Assert.True((await Check(package)).Ok);
    }

    [Fact]
    public async Task Running_again_adds_nothing()
    {
        var package = Pack();
        await Import(package);
        async Task<(int, int, int, int)> Rows()
        {
            await using var db = Db();
            return (await db.Documents.CountAsync(), await db.People.CountAsync(), await db.Folders.CountAsync(), await db.AuditEvents.CountAsync(e => e.Action == "import.event"));
        }
        var before = await Rows();
        Assert.Equal(4, before.Item4);
        var again = await Import(package);
        Assert.Empty(again.Problems);
        Assert.Equal((0, 0), (again.Documents, again.Events));
        Assert.Equal(before, await Rows());
    }

    [Fact]
    public async Task A_stopped_import_goes_on()
    {
        var package = Pack();
        var lost = Path.Combine(package.Folder, "files", files.Keys.Last());
        var body = File.ReadAllBytes(lost);
        File.Delete(lost);
        var first = await Import(package);
        Assert.Contains(first.Problems, p => p.Contains("交接.txt"));
        Assert.Equal(2, first.Documents);
        Assert.False((await Check(package)).Ok);
        File.WriteAllBytes(lost, body);
        var second = await Import(package);
        Assert.Empty(second.Problems);
        Assert.Equal(1, second.Documents);
        Assert.True((await Check(package)).Ok);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("manifest")]
    [InlineData("content")]
    [InlineData("path")]
    public async Task An_altered_package_is_refused(string what)
    {
        if (what == "path")
        {
            var old = JsonSerializer.Serialize(documents[0]);
            documents[0] = JsonSerializer.Deserialize<JsonElement>(old.Replace(files.Keys.First(), "../../secret"));
        }
        var package = Pack();
        if (what == "list") File.AppendAllText(Path.Combine(package.Folder, "people.jsonl"), "\n");
        if (what == "manifest") File.AppendAllText(Path.Combine(package.Folder, "manifest.json"), " ");
        if (what == "content")
        {
            // Found when the file is copied, so the document stays out and the rest goes on.
            File.WriteAllText(Path.Combine(package.Folder, "files", files.Keys.First()), "第Ｘ版");
            Assert.Contains((await Import(package)).Problems, p => p.Contains("計畫.txt"));
            await using var some = Db();
            Assert.False(await some.Documents.AnyAsync(d => d.Name == "計畫.txt"));
            return;
        }
        var fault = await Assert.ThrowsAsync<Fault>(() => Import(package));
        Assert.Equal("bad_package", fault.Code);
        await using var db = Db();
        Assert.False(await db.People.AnyAsync(p => p.Login == "amy"));
    }

    [Fact]
    public async Task The_same_login_needs_a_word()
    {
        people.Add(new { login = "member", name = "另一個人", unit = "eng", role = "employee", active = true, subject = (object?)null });
        Document(4, "member", "私人.txt", ["member"]);
        var package = Pack();
        var stopped = await Import(package);
        Assert.Contains(stopped.Conflicts, c => c.Contains("member"));
        Assert.Equal(0, stopped.Documents);
        await using (var db = Db()) Assert.False(await db.People.AnyAsync(p => p.Login == "amy"));
        // The name of somebody else, as left over from a rehearsal, is not enough.
        Assert.Contains((await Import(package, samePeople: ["amy"])).Conflicts, c => c.Contains("member"));
        var joined = await Import(package, samePeople: ["Member"]);
        Assert.Equal(4, joined.Documents);
        await using var after = Db();
        Assert.Equal(Ids["member"], (await after.Documents.SingleAsync(d => d.Name == "私人.txt")).ResponsibleId);
        Assert.Equal("測試 member", (await after.People.SingleAsync(p => p.Login == "member")).Name);
    }

    [Fact]
    public async Task The_same_department_needs_its_name()
    {
        await using (var db = Db())
        {
            db.Departments.Add(new() { Code = "ENG", Name = "工程部" });
            await db.SaveChangesAsync();
        }
        var package = Pack();
        Assert.Contains((await Import(package, samePeople: ["eng"])).Conflicts, c => c.Contains("ENG"));
        Assert.Equal(3, (await Import(package, sameDepartments: ["eng"])).Documents);
    }

    [Fact]
    public async Task What_left_people_had_is_handed_over_after_an_interruption_too()
    {
        for (var i = 10; i < 120; i++) Document(i, "ben", $"n{i}.txt", ["ben"]);
        var package = Pack();
        using var stop = new CancellationTokenSource();
        await using (var scope = Main.Services.CreateAsyncScope())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider.GetRequiredService<Importer>().Run(package.Folder, package.Digest, "admin", false, say: _ => stop.Cancel(), stop: stop.Token));
        Assert.Empty((await Import(package)).Problems);
        await using var db = Db();
        var handover = await db.Handovers.SingleAsync();
        // What a manager has finished stays finished, however often the command runs.
        await Sql($"update handovers set done_at = now() where id = '{handover.Id}'");
        await Import(package);
        Assert.Equal(handover.Id, await db.Handovers.Select(h => h.Id).SingleAsync());
    }

    [Fact]
    public async Task A_folder_of_another_account_is_explained()
    {
        var package = Pack();
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(Path.Combine(package.Folder, "people.jsonl"), UnixFileMode.None);
        var refused = await Assert.ThrowsAsync<Fault>(() => Import(package));
        Assert.Contains("1654", refused.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_identity_with_the_same_login_is_never_joined(bool twice)
    {
        if (twice) people.Add(new { login = "BEN", name = "另一個", unit = "eng", role = "employee", active = true, subject = (object?)null });
        else
        {
            await using var db = Db();
            db.People.Add(new() { Login = "ben", Name = "別人", Issuer = "https://idp.test", Subject = "u-99" });
            await db.SaveChangesAsync();
        }
        var stopped = await Import(Pack(), samePeople: ["ben"]);
        Assert.Contains(stopped.Conflicts, c => c.Contains("ben", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, stopped.Documents);
    }

    [Fact]
    public async Task The_company_identity_finds_its_person_under_another_login()
    {
        Guid known;
        await using (var db = Db())
        {
            var person = new Person { Login = "ben.chen", Name = "陳大文", Issuer = "https://idp.test", Subject = "u-2" };
            db.People.Add(person);
            await db.SaveChangesAsync();
            known = person.Id;
        }
        Assert.Empty((await Import(Pack())).Conflicts);
        await using var after = Db();
        Assert.Equal(known, (await after.Documents.SingleAsync(d => d.Name == "舊稿.txt")).ResponsibleId);
        Assert.False(await after.People.AnyAsync(p => p.Login == "ben"));
    }

    [Fact]
    public async Task Nobody_sees_more()
    {
        var package = Pack();
        await Import(package);
        var first = await Check(package);
        Assert.Empty(first.Wider);
        // Ben could read it on the old platform. He is told about, because the owner has to share it again.
        Assert.Contains(first.Lost, l => l is { Login: "ben", Document: "計畫.txt" });
        await using (var db = Db())
        {
            var plan = await db.Documents.SingleAsync(d => d.Name == "計畫.txt");
            db.Grants.Add(new() { SpaceId = plan.SpaceId, DocumentId = plan.Id, Kind = PrincipalKind.Person, PrincipalId = Ids["member"], Role = SpaceRole.Viewer });
            await db.SaveChangesAsync();
        }
        var wider = await Check(package);
        Assert.False(wider.Ok);
        Assert.Equal([new("member", "計畫.txt", 1)], wider.Wider);
    }

    [Fact]
    public async Task A_changed_file_or_level_is_found()
    {
        var package = Pack();
        await Import(package);
        Guid id;
        await using (var db = Db())
        {
            var version = await db.Versions.SingleAsync(v => v.Document.Name == "計畫.txt" && v.Number == 1);
            id = version.Id;
            await Fixture.Objects.Write(Zone.L2, version.ObjectKey!, new MemoryStream("改過了"u8.ToArray()));
            await db.Versions.Where(v => v.Document.Name == "交接.txt").ExecuteUpdateAsync(v => v.SetProperty(x => x.Level, Level.L1));
        }
        var check = await Check(package);
        Assert.False(check.Ok);
        Assert.Contains(check.Problems, p => p.Contains("計畫.txt") && p.Contains("第 1 版"));
        Assert.Contains(check.Problems, p => p.Contains("交接.txt") && p.Contains("分級"));
    }

    [Fact]
    public async Task Old_events_keep_their_time_and_the_chain_stays_whole()
    {
        await using (var scope = Main.Services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<AuditChain>().Extend();
        await Import(Pack());
        await using (var scope = Main.Services.CreateAsyncScope())
        {
            var chain = scope.ServiceProvider.GetRequiredService<AuditChain>();
            await chain.Extend();
            var check = await chain.Verify();
            Assert.True(check.Ok, string.Join(" ", check.Problems));
        }
        await using var db = Db();
        Assert.Equal(await db.AuditEvents.CountAsync(), await db.AuditLinks.CountAsync());
        var plan = await db.Documents.SingleAsync(d => d.Name == "計畫.txt");
        var old = await db.AuditEvents.SingleAsync(e => e.Action == "import.event" && e.DocumentId == plan.Id);
        Assert.Equal("2026-03-01T01:02:03+00:00", old.Detail!.RootElement.GetProperty("at").GetString());
        Assert.Equal("upload", old.Detail.RootElement.GetProperty("kind").GetString());
        Assert.Equal(plan.ResponsibleId, old.ActorId);
    }

    [Fact]
    public async Task Local_accounts_cannot_sign_in_until_reset()
    {
        await Import(Pack());
        var client = Main.CreateClient();
        client.DefaultRequestHeaders.Add("X-TraceCase", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new { login = "amy", password = Password })).StatusCode);
        await using var db = Db();
        Assert.Null((await db.People.SingleAsync(p => p.Login == "amy")).PasswordHash);
        var ben = await db.People.SingleAsync(p => p.Login == "ben");
        Assert.Equal(("https://idp.test", "u-2"), (ben.Issuer, ben.Subject));
    }

    [Fact]
    public async Task A_dry_run_changes_nothing()
    {
        await using var db = Db();
        var before = await db.AuditEvents.CountAsync();
        var result = await Import(Pack(), dryRun: true);
        Assert.Equal((3, 3, 4), (result.People, result.Documents, result.Events));
        Assert.False(await db.People.AnyAsync(p => p.Login == "amy"));
        Assert.Equal(before, await db.AuditEvents.CountAsync());
    }

    [Fact]
    public async Task Names_that_clash_get_a_number_and_a_file_nobody_read_has_no_preview()
    {
        Document(5, "Amy", "計畫.TXT", ["Amy"], folder: "專案/甲", opaque: true);
        await Import(Pack());
        await using var db = Db();
        var second = await db.Documents.SingleAsync(d => d.Name == "計畫 (2).TXT");
        var version = await db.Versions.SingleAsync(v => v.DocumentId == second.Id);
        Assert.NotNull(version.PreviewNotice);
        Assert.False(await db.Jobs.AnyAsync(j => j.VersionId == version.Id));
    }

    [Fact]
    public async Task The_old_receipts_and_their_key_are_locked_away()
    {
        receipts.Add(new { payload = new { schema = "tracecase-case/1", id = 7 }, signature = "abc" });
        var package = Pack();
        await Import(package);
        var kept = (await Fixture.Objects.Locked($"imported/{package.Digest[..16]}/")).ToDictionary(k => Path.GetFileName(k.Key), k => k.Content);
        foreach (var name in new[] { "manifest.json", "receipts.jsonl", "signing.pub", "skipped.jsonl" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(package.Folder, name)), kept[name]);
    }

    [Fact]
    public async Task A_version_added_after_the_first_import_is_named()
    {
        await Import(Pack());
        documents.RemoveAt(0);
        Document(1, "Amy", "計畫.txt", ["Amy"], folder: "專案/甲", contents: ["第一版", "第二版", "第三版"]);
        var package = Pack();
        Assert.Contains((await Import(package)).Problems, p => p.Contains("計畫.txt") && p.Contains("新版本"));
        Assert.Contains((await Check(package)).Problems, p => p.Contains("第 3 版"));
    }

    [Fact]
    public async Task A_top_secret_document_is_refused()
    {
        Document(6, "Amy", "極機密.txt", ["Amy"], level: "L5");
        Assert.Equal("bad_package", (await Assert.ThrowsAsync<Fault>(() => Import(Pack()))).Code);
    }

    [Fact]
    public async Task Only_a_platform_administrator_may_import()
    {
        var fault = await Assert.ThrowsAsync<Fault>(() => Import(Pack(), actor: "member"));
        Assert.Equal("duty_required", fault.Code);
    }

    [Fact]
    public async Task A_colleagues_new_file_is_previewed_before_the_imported_ones()
    {
        await Import(Pack());
        await using (var db = Db())
        {
            db.Jobs.Add(new() { Kind = JobKind.Preview, VersionId = await db.Versions.Select(v => v.Id).FirstAsync(), AvailableAt = Clock.GetUtcNow() });
            await db.SaveChangesAsync();
        }
        await using var scope = Main.Services.CreateAsyncScope();
        Assert.False((await scope.ServiceProvider.GetRequiredService<JobQueue>().Claim([JobKind.Preview], TimeSpan.Zero))!.Bulk);
    }
}
