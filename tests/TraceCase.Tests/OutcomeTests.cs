using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class OutcomeTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly byte[] Bytes = "差旅費 1200"u8.ToArray();
    string revision = "1", requireAntivirus = "false", hold = "L5";

    protected override void Configure(IWebHostBuilder builder) => builder
        .UseSetting("Policy:Revision", revision).UseSetting("Policy:RequireAntivirus", requireAntivirus).UseSetting("Policy:Hold", hold);

    async Task<(HttpClient Engine, JobTicket Job, Guid Version)> Inspecting(string name = "a.txt", string? level = null)
    {
        var (_, version) = await Upload(name, Bytes, level: level);
        await RunInternal();
        var engine = Engine(Main);
        return (engine, (await Claim(engine, "inspect"))!, version);
    }

    async Task Is(Guid version, Safety safety, string? reason = null)
    {
        var v = await Version(version);
        Assert.Equal((safety, reason), (v.Safety, v.Reason));
    }

    static Task<bool> Exists(Zone zone, string key, Fixture f) => f.Objects.Open(zone, key).ContinueWith(t => t.IsCompletedSuccessfully);

    [Fact]
    public async Task A_clean_file_is_released_to_its_zone_and_leaves_quarantine()
    {
        var (engine, job, id) = await Inspecting(level: "L3");
        var quarantined = (await Version(id)).ObjectKey!;
        await Done(engine, job, Scan(Level.L2));
        await Is(id, Safety.Checking);
        await RunInternal();
        var v = await Version(id);
        Assert.Equal((Safety.Available, Level.L3, Level.L3, 1), (v.Safety, v.Level, v.Document.Level, v.Document.CurrentVersion));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Bytes)), v.Sha256);
        await using (var stored = await Fixture.Objects.Open(Zone.L3, v.ObjectKey!)) Assert.Equal(SHA256.HashData(Bytes), await SHA256.HashDataAsync(stored));
        Assert.False(await Exists(Zone.Q, quarantined, Fixture));
        var preview = (await Claim(engine))!;
        Assert.Equal(("preview", Level.L3), (preview.Kind, preview.Scan!.Level)); // Masked like L3, although inspection found L2.
        await using var db = Db();
        Assert.Equal(["version.upload", "version.inspect", "version.release"], await db.AuditEvents.Where(e => e.VersionId == id).OrderBy(e => e.Id).Select(e => e.Action).ToListAsync());
    }

    [Fact]
    public async Task A_wrong_client_hash_blocks_the_file()
    {
        var (_, id) = await Upload("a.txt", Bytes, sha256: new string('A', 64));
        var key = (await Version(id)).ObjectKey!;
        await RunInternal();
        await Is(id, Safety.Blocked, "hash_mismatch");
        Assert.False(await Exists(Zone.Q, key, Fixture));
        Assert.Null(await Claim(Engine(Main)));
    }

    [Fact]
    public async Task An_unreadable_format_waits_for_a_person_at_L4_or_above()
    {
        var (engine, job, id) = await Inspecting("a.zip");
        await Done(engine, job, Scan(Level.L2, "opaque"));
        await RunInternal();
        await Is(id, Safety.NeedsReview, "opaque");
        Assert.Equal(Level.L4, (await Version(id)).Level);
    }

    [Fact]
    public async Task A_level_at_the_hold_line_waits_for_a_person()
    {
        hold = "L4";
        Main = Api();
        var (engine, job, id) = await Inspecting();
        await Done(engine, job, Scan(Level.L4));
        await Is(id, Safety.NeedsReview, "level_hold");
    }

    [Fact]
    public async Task A_blocked_new_version_leaves_the_current_version_readable()
    {
        var (document, first) = await Publish("a.txt", Bytes);
        var (_, second) = await Upload("a.txt", "key"u8.ToArray(), documentId: document, baseVersion: 1);
        var key = (await Version(second)).ObjectKey!;
        await RunInternal();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "inspect"))!, Scan(Level.L5, "blocked", "infected", reason: "malware"));
        await Is(second, Safety.Blocked, "malware");
        Assert.False(await Exists(Zone.Q, key, Fixture));
        var v = await Version(first);
        Assert.Equal((Safety.Available, 1, Level.L2), (v.Safety, v.Document.CurrentVersion, v.Document.Level));
        await Publish("a.txt", Bytes, documentId: document, baseVersion: 1); // The way forward stays open.
        Assert.Equal(3, (await Version(first)).Document.CurrentVersion);
    }

    [Fact]
    public async Task A_report_under_an_old_policy_is_discarded()
    {
        var (engine, job, id) = await Inspecting();
        revision = "2";
        Main = Api();
        await Done(Engine(Main), job, Scan());
        await Is(id, Safety.Checking);
        var again = (await Claim(Engine(Main), "inspect"))!;
        Assert.Equal((2, true), (again.Policy.Revision, again.Id != job.Id));
        await Done(Engine(Main), again, Scan());
        await RunInternal();
        await Is(id, Safety.Available);
    }

    [Fact]
    public async Task Missing_antivirus_never_releases_when_it_is_required()
    {
        requireAntivirus = "true";
        Main = Api();
        var (engine, job, id) = await Inspecting();
        await Done(engine, job, Scan(antivirus: "off"));
        await RunInternal();
        await Is(id, Safety.Checking);
        Assert.Null(await Claim(engine, "inspect"));
        Clock.Offset += TimeSpan.FromSeconds(6);
        await Done(engine, (await Claim(engine, "inspect"))!, Scan());
        await RunInternal();
        await Is(id, Safety.Available);
    }

    [Fact]
    public async Task What_was_too_large_to_scan_is_never_released_by_itself()
    {
        requireAntivirus = "true";
        Main = Api();
        var (engine, job, id) = await Inspecting();
        await Refused(422, "bad_result", Report(engine, job, "done", new { result = Scan(antivirus: "large") }));
        await Done(engine, job, Scan(antivirus: "large") with { Verdict = "opaque" });
        await RunInternal();
        await Is(id, Safety.NeedsReview, "opaque");
    }

    [Fact]
    public async Task An_outage_retries_with_growing_pauses_and_never_gives_up()
    {
        var (engine, job, id) = await Inspecting();
        var pauses = new List<int>();
        for (var i = 0; i < 9; i++)
        {
            Assert.True((await Report(engine, job, "fail", new FailReport("dependency_unavailable", true))).IsSuccessStatusCode);
            var waited = 0;
            JobTicket? next;
            while ((next = await Claim(engine, "inspect")) is null) { Clock.Offset += TimeSpan.FromSeconds(5); waited += 5; }
            job = next;
            pauses.Add(waited);
        }
        Assert.Equal([5, 10, 20, 40, 80, 160, 300, 300, 300], pauses);
        await Is(id, Safety.Checking);
    }

    [Theory]
    [InlineData(true)] // The engine reports a failure.
    [InlineData(false)] // The engine crashes and says nothing.
    public async Task Three_failures_ask_a_person_to_look(bool reports)
    {
        var (engine, job, id) = await Inspecting();
        for (var i = 0; i < 3; i++)
        {
            await Is(id, Safety.Checking);
            if (reports) await Report(engine, job, "fail", new FailReport("crash", true));
            Clock.Offset += TimeSpan.FromSeconds(121);
            if (i < 2) job = (await Claim(engine, "inspect"))!;
        }
        Assert.Null(await Claim(engine, "inspect"));
        await RunInternal();
        await Is(id, Safety.NeedsReview, "inspection_failed");
        Assert.Equal(Level.L4, (await Version(id)).Level); // Nobody knows what is inside.
    }

    [Theory]
    //          chosen detected previous expected
    [InlineData(null, Level.L1, null, Level.L1)]
    [InlineData(Level.L3, Level.L2, null, Level.L3)]
    [InlineData(Level.L1, Level.L4, Level.L2, Level.L4)]
    [InlineData(Level.L1, Level.L2, Level.L3, Level.L3)]
    public void The_final_level_is_the_highest(Level? chosen, Level detected, Level? previous, Level expected) =>
        Assert.Equal(expected, LevelRules.Final(chosen, detected, previous));

    [Fact]
    public async Task A_corrupted_file_is_never_released()
    {
        var (engine, job, id) = await Inspecting();
        await Done(engine, job, Scan());
        await Fixture.Objects.Write(Zone.Q, (await Version(id)).ObjectKey!, new MemoryStream("tampered"u8.ToArray()));
        await RunInternal();
        await Is(id, Safety.Checking);
        await Fixture.Objects.Write(Zone.Q, (await Version(id)).ObjectKey!, new MemoryStream(Bytes));
        Clock.Offset += TimeSpan.FromMinutes(1);
        await RunInternal();
        await Is(id, Safety.Available);
    }

    [Fact]
    public async Task Raising_the_level_suspends_shares()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        await using (var db = Db())
        {
            db.Add(new Grant { SpaceId = World.FinanceSpace.Id, DocumentId = document, Kind = PrincipalKind.Person, PrincipalId = Ids["hr"], Role = SpaceRole.Viewer });
            await db.SaveChangesAsync();
        }
        async Task<bool> Suspended() { await using var db = Db(); return (await db.Grants.SingleAsync(g => g.DocumentId == document)).SuspendedAt is not null; }
        await Publish("a.txt", Bytes, Level.L1, documentId: document, baseVersion: 1);
        Assert.False(await Suspended());
        await Publish("a.txt", Bytes, Level.L3, documentId: document, baseVersion: 2);
        Assert.True(await Suspended());
    }
}
