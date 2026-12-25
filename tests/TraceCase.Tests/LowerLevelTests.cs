using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class LowerLevelTests(Fixture fixture) : ApprovalTest(fixture)
{
    static readonly byte[] Bytes = "已公開的年報"u8.ToArray();

    /// <summary>Approved by the manager and by security. Moving the file is left to do.</summary>
    async Task<Guid> Approved(Guid version, string level = "L2")
    {
        var id = await Ask("member", "LowerLevel", version, new { level });
        Assert.Equal("boss | admin", await People(id));
        await Ok(Approve("boss", id));
        await Ok(Approve("admin", id));
        Assert.Equal(ApprovalState.Signing, (await Case(id)).State);
        return id;
    }

    async Task<byte[]> Read(string who, Guid version)
    {
        var asked = await (await As(who)).PostAsJsonAsync($"/api/versions/{version}/download", new { purpose = "對帳" });
        return await (await As(who)).GetByteArrayAsync((await Json(asked)).GetProperty("url").GetString());
    }

    Task<IReadOnlyList<string>> Stored(Zone zone, Guid version) => Fixture.Objects.List(zone, $"versions/{version:n}");

    [Fact]
    public async Task Lowering_moves_the_file_and_checks_its_digest()
    {
        var (document, version) = await Publish("a.txt", Bytes, Level.L4);
        var before = await Version(version);
        var id = await Approved(version);
        Assert.Equal((Level.L4, Level.L4), ((await Version(version)).Level, (await Version(version)).Document.Level));
        await RunInternal();
        var after = await Version(version);
        Assert.Equal((ApprovalState.Done, Level.L2, Level.L2), ((await Case(id)).State, after.Level, after.Document.Level));
        Assert.Equal(before.Sha256, after.Sha256);
        Assert.Equal((0, 1), ((await Stored(Zone.L4, version)).Count, (await Stored(Zone.L2, version)).Count));
        Assert.Equal(Bytes, await Read("viewer", version)); // L2 downloads directly.
        var engine = Engine(Main);
        Assert.Equal(version, (await Claim(engine, "preview")) is { } job ? (await JobVersion(job.Id)) : default); // Drawn again for the new level.
        await using var db = Db();
        var log = (await db.AuditEvents.SingleAsync(e => e.DocumentId == document && e.Action == "document.lower")).Detail!.RootElement;
        Assert.Equal(("L4", "L2"), (log.GetProperty("from").GetString(), log.GetProperty("to").GetString()));
    }

    async Task<Guid> JobVersion(Guid job)
    {
        await using var db = Db();
        return await db.Jobs.Where(j => j.Id == job).Select(j => j.VersionId).SingleAsync();
    }

    [Fact]
    public async Task A_damaged_file_is_not_moved()
    {
        var (_, version) = await Publish("a.txt", Bytes, Level.L4);
        var id = await Approved(version);
        await Fixture.Objects.Write(Zone.L4, (await Version(version)).ObjectKey!, new MemoryStream("something else"u8.ToArray()));
        for (var i = 0; i < JobQueue.MaxAttempts; i++) { await RunInternal(); Clock.Offset += TimeSpan.FromMinutes(1); }
        SignOutAll();
        Assert.Equal((ApprovalState.Failed, "integrity", Level.L4), ((await Case(id)).State, (await Case(id)).Problem, (await Version(version)).Level));
        Assert.Empty(await Stored(Zone.L2, version));
        // Once the file is restored an administrator can continue. Nobody has to approve again.
        await Fixture.Objects.Write(Zone.L4, (await Version(version)).ObjectKey!, new MemoryStream(Bytes));
        await Ok((await As("admin")).PostAsJsonAsync($"/api/admin/approvals/{id}/retry", new { }));
        await RunInternal();
        Assert.Equal((ApprovalState.Done, Level.L2), ((await Case(id)).State, (await Version(version)).Level));
    }

    [Fact]
    public async Task Lost_server_while_moving_leaves_a_readable_file()
    {
        var (_, version) = await Publish("a.txt", Bytes, Level.L3);
        var id = await Approved(version, "L1");
        await using (var scope = Main.Services.CreateAsyncScope())
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<JobQueue>().Claim([JobKind.Relocate], TimeSpan.Zero, CancellationToken.None));
        await Fixture.Objects.Write(Zone.L1, $"versions/{version:n}", new MemoryStream("half"u8.ToArray())); // It died in the middle.
        Assert.Equal(Bytes, await Read("viewer", version));
        Clock.Offset += JobQueue.LeaseTime + TimeSpan.FromSeconds(1);
        await RunInternal();
        Assert.Equal((ApprovalState.Done, Level.L1), ((await Case(id)).State, (await Version(version)).Level));
        Assert.Equal(Bytes, await Read("viewer", version));
    }

    [Theory]
    [InlineData("L4")]
    [InlineData("L5")]
    [InlineData(null)]
    public async Task Lowering_cannot_raise_or_reach_the_same_level(string? level)
    {
        var (_, version) = await Publish("a.txt", Bytes, Level.L4);
        await Refused(422, "bad_level", TryAsk("member", "LowerLevel", version, level is null ? null : new { level }));
    }

    [Fact]
    public async Task Only_editors_ask_and_only_for_the_current_version_and_once()
    {
        var (document, first) = await Publish("a.txt", Bytes, Level.L4);
        await Refused(403, "forbidden", TryAsk("viewer", "LowerLevel", first, new { level = "L2" }));
        await Ok(TryAsk("member", "LowerLevel", first, new { level = "L2" }));
        await Refused(409, "already_requested", TryAsk("clerk", "LowerLevel", first, new { level = "L3" }));
        await Publish("a.txt", "v2"u8.ToArray(), Level.L4, documentId: document, baseVersion: 1);
        await Refused(422, "not_latest", TryAsk("member", "LowerLevel", first, new { level = "L2" }));
    }

    [Fact]
    public async Task A_newer_version_keeps_the_document_at_its_level()
    {
        var (document, first) = await Publish("a.txt", Bytes, Level.L4);
        var id = await Approved(first);
        await using (var db = Db()) // Released between the approval and the move.
        {
            db.Add(new Core.Documents.Version { DocumentId = document, Number = 2, Size = 1, Level = Level.L4, Safety = Safety.Available, UploadedById = Ids["member"], ObjectKey = "x", Sha256 = Digest });
            await db.SaveChangesAsync();
            await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.CurrentVersion, 2));
        }
        await RunInternal();
        var after = await Version(first);
        Assert.Equal((ApprovalState.Done, Level.L2, Level.L4), ((await Case(id)).State, after.Level, after.Document.Level));
    }

    [Fact]
    public async Task Publishing_and_moving_never_overlap()
    {
        var (document, version) = await Publish("a.docx", Bytes, Level.L4);
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Notice.Id));
        var lower = await Ask("member", "LowerLevel", version, new { level = "L2" });
        await Ok(Approve("boss", lower));
        var publish = await Submit("member", version);
        await Refused(409, "in_review", Approve("admin", lower));
        await Ok(Act("member", publish, "withdraw"));
        await Ok(Approve("admin", lower));
        await Refused(409, "moving", TrySubmit("member", version));
        await RunInternal();
        await Submit("member", version);
    }

    [Fact]
    public async Task Suspended_shares_stay_suspended_after_lowering()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        await Json(await (await As("boss")).PostAsJsonAsync($"/api/documents/{document}/shares", new { kind = "Person", principalId = Ids["hr"], role = "Viewer" }));
        var (_, second) = await Publish("a.txt", "v2"u8.ToArray(), Level.L4, documentId: document, baseVersion: 1);
        await Approved(second);
        await RunInternal();
        Assert.Equal(Level.L2, (await Version(second)).Document.Level);
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("hr")).GetAsync($"/api/documents/{document}")).StatusCode);
    }
}
