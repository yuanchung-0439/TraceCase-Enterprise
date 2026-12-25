using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Tests;

/// <summary>What the independent review of the approval stage found.</summary>
public class ApprovalFindingTests(Fixture fixture) : ApprovalTest(fixture)
{
    static readonly byte[] Bytes = "The travel limit is ten thousand."u8.ToArray();

    protected override void Configure(IWebHostBuilder builder) =>
        builder.UseSetting("External:Enabled", "true").UseSetting("External:BaseUrl", "https://share.test");

    async Task Preview()
    {
        var engine = Engine(Main);
        while (await Claim(engine, "preview") is { } job)
        {
            var put = new HttpRequestMessage(HttpMethod.Put, $"/internal/jobs/{job.Id}/parts/1") { Content = JsonContent.Create(new { mode = "text", text = "page", rows = (string[][]?)null, image = (string?)null, notice = (string?)null }) };
            put.Headers.Add("X-Lease", job.Lease.ToString());
            await Ok(engine.SendAsync(put));
            await Done(engine, job, new PreviewResult(1, null));
        }
    }

    async Task<(Guid Document, Guid Version)> InForce(Level level = Level.L2)
    {
        var (document, version) = await Publish("notice.txt", Bytes, level);
        await Preview();
        await using var db = Db();
        await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Notice.Id));
        await Ok(Approve("boss", await Submit("member", version)));
        return (document, version);
    }

    async Task<HttpStatusCode> Status(string who, string url) => (await (await As(who)).GetAsync(url)).StatusCode;
    async Task<Level> LevelOf(Guid document)
    {
        await using var db = Db();
        return await db.Documents.Where(d => d.Id == document).Select(d => d.Level).SingleAsync();
    }
    HttpClient Outside() => Main.CreateClient(new() { BaseAddress = new("https://localhost"), HandleCookies = false });
    async Task<string> Address(Guid approval) =>
        new Uri((await Json(await Act("member", approval, "link"))).GetProperty("url").GetString()!).AbsolutePath;

    [Fact]
    public async Task A_draft_at_a_higher_level_changes_nothing_for_readers_until_it_is_in_force()
    {
        var (document, version) = await InForce();
        await Ok((await As("boss")).PostAsJsonAsync($"/api/documents/{document}/shares", new { kind = "Person", principalId = Ids["hr"], role = "Viewer" }));
        var link = await Ask("member", "External", version, new { recipient = "乙公司", until = Today.AddDays(5), downloads = 5 });
        await Ok(Approve("boss", link));
        var path = await Address(link);

        await Publish("notice.txt", Bytes, Level.L4, documentId: document, baseVersion: 1);
        await Preview();
        foreach (var who in new[] { "viewer", "hr" })
        {
            var seen = await Get(await As(who), $"/api/documents/{document}");
            Assert.Equal(("L2", "Direct", 1), (seen.GetProperty("level").GetString(), seen.GetProperty("downloadRule").GetString(), seen.GetProperty("currentVersion").GetInt32()));
            Assert.Equal(HttpStatusCode.OK, await Status(who, $"/api/versions/{version}/pages/1"));
            await Ok((await As(who)).PostAsJsonAsync($"/api/versions/{version}/download", new { }));
        }
        Assert.Equal(HttpStatusCode.OK, (await Outside().GetAsync(path)).StatusCode);
        var editor = await Get(await As("member"), $"/api/documents/{document}");
        Assert.Equal(("L4", "Approval"), (editor.GetProperty("level").GetString(), editor.GetProperty("downloadRule").GetString()));

        // A third version cannot slip below the draft before it.
        await Publish("notice.txt", Bytes, Level.L1, documentId: document, baseVersion: 2);
        await using var db = Db();
        var third = await db.Versions.AsNoTracking().SingleAsync(v => v.DocumentId == document && v.Number == 3);
        Assert.Equal(Level.L4, third.Level);

        await Ok(Approve("boss", await Submit("member", third.Id)));
        Assert.Equal(Level.L4, await LevelOf(document));
        Assert.Equal(HttpStatusCode.NotFound, await Status("hr", $"/api/documents/{document}")); // The share waits for the responsible person.
        Assert.Equal(HttpStatusCode.NotFound, (await Outside().GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Without_a_type_the_newest_version_counts_so_its_level_does_too()
    {
        var (document, _) = await InForce();
        await Ok((await As("boss")).PostAsJsonAsync($"/api/documents/{document}/shares", new { kind = "Person", principalId = Ids["hr"], role = "Viewer" }));
        await Publish("notice.txt", Bytes, Level.L4, documentId: document, baseVersion: 1);
        var boss = await As("boss");
        var seen = await Get(boss, $"/api/documents/{document}");
        var change = new HttpRequestMessage(HttpMethod.Patch, $"/api/documents/{document}")
        { Content = JsonContent.Create(new { name = "notice.txt", responsibleId = Ids["member"], typeId = (Guid?)null }) };
        change.Headers.TryAddWithoutValidation("If-Match", $"\"{seen.GetProperty("revision").GetUInt32()}\"");
        await Ok(boss.SendAsync(change));
        Assert.Equal(Level.L4, await LevelOf(document));
        Assert.Equal(HttpStatusCode.NotFound, await Status("hr", $"/api/documents/{document}"));
    }

    [Fact]
    public async Task Lowering_a_draft_leaves_the_level_of_the_version_in_force()
    {
        var (document, _) = await InForce(Level.L3);
        await Publish("notice.txt", Bytes, Level.L3, documentId: document, baseVersion: 1);
        await using var db = Db();
        var draft = await db.Versions.AsNoTracking().SingleAsync(v => v.DocumentId == document && v.Number == 2);
        var id = await Ask("member", "LowerLevel", draft.Id, new { level = "L2" });
        await Ok(Approve("boss", id));
        await Ok(Approve("admin", id));
        await RunInternal();
        Assert.Equal((ApprovalState.Done, Level.L2), ((await Case(id)).State, (await Version(draft.Id)).Level));
        Assert.Equal(Level.L3, await LevelOf(document));
    }

    [Fact]
    public async Task An_administrator_closes_a_failed_case_nobody_else_can_end()
    {
        var (document, version) = await Draft(Notice);
        var id = await Submit("member", version);
        await using (var db = Db())
        {
            await db.Approvals.Where(a => a.Id == id).ExecuteUpdateAsync(a => a.SetProperty(x => x.State, ApprovalState.Failed).SetProperty(x => x.Problem, "check_failed"));
            await db.People.Where(p => p.Id == Ids["member"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.Active, false));
        }
        var admin = await As("admin");
        Assert.Equal(["retry", "close"], (await Get(admin, $"/api/approvals/{id}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()!));
        Assert.Equal(HttpStatusCode.Forbidden, (await (await As("boss")).PostAsJsonAsync($"/api/admin/approvals/{id}/close", new { note = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync($"/api/admin/approvals/{id}/close", new { note = " " })).StatusCode);
        await Ok(admin.PostAsJsonAsync($"/api/admin/approvals/{id}/close", new { note = "原檔簽章已損壞" }));
        Assert.Equal((ApprovalState.Returned, 1, Stage.Draft), await Now(id));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/admin/approvals/{id}/close", new { note = "again" })).StatusCode);
        await Ok((await As("boss")).DeleteAsync($"/api/documents/{document}"));
    }

    [Fact]
    public async Task Someone_without_access_to_the_document_gets_no_new_address()
    {
        var (document, version) = await Publish("secret.txt", Bytes, Level.L3);
        var id = await Ask("member", "External", version, new { recipient = "乙公司", until = Today.AddDays(5), downloads = 5 });
        await Ok(Approve("boss", id));
        await Ok(Approve("admin", id));
        await Address(id);
        await using (var db = Db())
        {
            await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.ResponsibleId, Ids["boss"]));
            await db.Positions.Where(p => p.PersonId == Ids["member"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.DepartmentId, World.Hr.Id));
        }
        Assert.Equal(HttpStatusCode.NotFound, await Status("member", $"/api/documents/{document}"));
        Assert.Equal(HttpStatusCode.NotFound, (await Act("member", id, "link")).StatusCode);
    }

    [Fact]
    public async Task Retiring_ends_approved_later_versions_and_links_too()
    {
        var (document, first) = await InForce();
        var link = await Ask("member", "External", first, new { recipient = "乙公司", until = Today.AddDays(5), downloads = 5 });
        await Ok(Approve("boss", link));
        var path = await Address(link);
        await Publish("notice.txt", Bytes, documentId: document, baseVersion: 1);
        await using var db = Db();
        var second = await db.Versions.AsNoTracking().SingleAsync(v => v.DocumentId == document && v.Number == 2);
        await Ok(Approve("boss", await Submit("member", second.Id, terms: new { effectiveOn = Today.AddDays(3) })));
        Assert.Equal(HttpStatusCode.OK, (await Outside().GetAsync(path)).StatusCode);

        await Ok((await As("boss")).PostAsJsonAsync($"/api/documents/{document}/retire", new { reason = "制度廢除" }));
        Assert.Equal((Stage.Retired, Stage.Retired), ((await Version(first)).Stage, (await Version(second.Id)).Stage));
        Assert.Equal(HttpStatusCode.NotFound, (await Outside().GetAsync(path)).StatusCode);
        Clock.Offset += TimeSpan.FromDays(4);
        SignOutAll();
        Assert.Equal(HttpStatusCode.NotFound, await Status("viewer", $"/api/documents/{document}"));
    }

    [Fact]
    public async Task An_approved_version_can_be_cancelled_before_its_day()
    {
        var (document, version) = await Draft(Notice);
        await Ok(Approve("boss", await Submit("member", version, terms: new { effectiveOn = Today.AddDays(3) })));
        await Ok((await As("boss")).PostAsJsonAsync($"/api/documents/{document}/retire", new { reason = "不發布了" }));
        Assert.Equal(Stage.Retired, (await Version(version)).Stage);
        Assert.Equal(HttpStatusCode.Conflict, (await (await As("boss")).PostAsJsonAsync($"/api/documents/{document}/retire", new { reason = "x" })).StatusCode);
    }

    [Fact]
    public async Task Pages_that_refresh_themselves_do_not_keep_a_session_alive()
    {
        var boss = await As("boss");
        for (var minutes = 5; minutes <= 35; minutes += 5)
        {
            Clock.Offset += TimeSpan.FromMinutes(5);
            var refresh = new HttpRequestMessage(HttpMethod.Get, "/api/inbox");
            refresh.Headers.Add("X-Background", "1");
            Assert.Equal(minutes < 30 ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await boss.SendAsync(refresh)).StatusCode);
        }
    }
}
