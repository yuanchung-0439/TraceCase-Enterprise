using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;
using TraceCase.Core.Security;

namespace TraceCase.Tests;

public class SecurityTests(Fixture fixture) : GovernanceTest(fixture)
{
    static readonly object Terms = new { l1 = "Direct", l2 = "Direct", l3 = "Purpose", downloadMinutes = 15, bulkDownloads = 50, nightFrom = 22, nightTo = 6 };

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Ids["guard"] = (await Person("guard", Duty.Security)).Id;
        Ids["auditor"] = (await Person("auditor", Duty.Audit)).Id;
        // Noon, so night rules stay out of the way.
        Clock.Stop();
        At(12);
    }

    /// <summary>Moves the clock forward to the next time it is this hour in Taipei.</summary>
    void At(int hour)
    {
        var local = Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
        Clock.Offset += TimeSpan.FromMinutes(((hour * 60 + 5 - (local.Hour * 60 + local.Minute)) % 1440 + 1440) % 1440);
        SignOutAll();
    }

    async Task Look(WebApplicationFactory<Program>? host = null)
    {
        await using var scope = (host ?? Main).Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Alerts>().Run();
    }

    async Task Downloads(string who, int count, Level level = Level.L2, TimeSpan ago = default)
    {
        await using var db = Db();
        for (var i = 0; i < count; i++)
            db.AuditEvents.Add(new() { At = Clock.GetUtcNow() - ago, ActorId = Ids[who], Action = "download.start", Result = "ok", DocumentId = World.Budget.Id, Detail = JsonSerializer.SerializeToDocument(new { level = level.ToString() }) });
        await db.SaveChangesAsync();
    }

    async Task<JsonElement[]> Cases(string who = "guard") => [.. (await Get(await As(who), "/api/security/cases")).GetProperty("items").EnumerateArray()];
    static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();
    static (string, int) Sort(JsonElement item) => (item.GetProperty("kind").GetString()!, item.GetProperty("count").GetInt32());

    [Fact]
    public async Task Many_downloads_open_one_case_and_it_grows()
    {
        await Downloads("member", 40, ago: TimeSpan.FromMinutes(70)); // Too long ago to count together.
        await Downloads("member", 50);
        await Look();
        Assert.Empty(await Cases());
        await Downloads("member", 1);
        await Task.WhenAll(Look(), Look(), Look(Api()));
        var one = Assert.Single(await Cases());
        Assert.Equal(("BulkDownloads", 51), Sort(one));
        Assert.Equal("測試 member", one.GetProperty("subject").GetProperty("name").GetString());
        Clock.Offset += TimeSpan.FromHours(3);
        SignOutAll();
        await Downloads("member", 5);
        await Look();
        Assert.Equal(("BulkDownloads", 56), Sort(Assert.Single(await Cases())));
        await using var db = Db();
        Assert.Equal(1, await db.Notices.CountAsync(n => n.PersonId == Ids["guard"] && n.Kind == NoticeKind.CaseOpened));
        // The next day is a new matter.
        Clock.Offset += TimeSpan.FromHours(24);
        SignOutAll();
        await Downloads("member", 60);
        await Look();
        Assert.Equal(2, (await Cases()).Length);
        var seen = await Get(await As("guard"), $"/api/security/cases/{Id(one)}");
        Assert.Equal("download.start", seen.GetProperty("events")[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task Night_downloads_of_sensitive_files_are_reported()
    {
        await Downloads("member", 3, Level.L3);
        await Look();
        Assert.Empty(await Cases());
        At(23);
        await Downloads("clerk", 3, Level.L2);
        await Look();
        Assert.Empty(await Cases());
        // The real way, so the level is known to be written down.
        var (_, version) = await Publish("薪資.txt", "x"u8.ToArray(), Level.L3);
        var link = (await Json(await (await As("member")).PostAsJsonAsync($"/api/versions/{version}/download", new { purpose = "對帳" }))).GetProperty("url").GetString();
        Assert.Equal(HttpStatusCode.OK, (await (await As("member")).GetAsync(link)).StatusCode);
        await Look();
        Assert.Equal(("NightDownloads", 1), Sort(Assert.Single(await Cases())));
    }

    [Fact]
    public async Task Guessing_a_password_until_the_lock_opens_a_case()
    {
        var stranger = Browser(Main);
        for (var i = 0; i < 6; i++)
            foreach (var login in new[] { "boss", "nobody" })
                await stranger.PostAsJsonAsync("/api/auth/login", new { login, password = "wrong password " + i });
        await Look();
        Assert.Equal(("SignInGuessing", 5), Sort(Assert.Single(await Cases())));
    }

    [Fact]
    public async Task Closing_needs_a_second_person()
    {
        await Downloads("member", 51);
        await Look();
        var id = Id((await Cases())[0]);
        await Refused(403, "duty_required", TryPost("boss", $"/api/security/cases/{id}/notes", new { note = "x" }));
        await Ok(TryPost("guard", $"/api/security/cases/{id}/take"));
        await Ok(TryPost("guard", $"/api/security/cases/{id}/notes", new { note = "已聯絡本人" }));
        await Refused(409, "wrong_state", TryPost("auditor", $"/api/security/cases/{id}/review", new { approve = true, note = "同意" }));
        await Ok(TryPost("guard", $"/api/security/cases/{id}/conclude", new { note = "季結作業，屬正常" }));
        await Refused(403, "second_person", TryPost("guard", $"/api/security/cases/{id}/review", new { approve = true, note = "同意" }));
        await Ok(TryPost("auditor", $"/api/security/cases/{id}/review", new { approve = false, note = "請附證明" }));
        Assert.Equal("Open", (await Cases())[0].GetProperty("state").GetString());
        await Ok(TryPost("guard", $"/api/security/cases/{id}/conclude", new { note = "已附主管說明" }));
        await Ok(TryPost("auditor", $"/api/security/cases/{id}/review", new { approve = true, note = "同意結案" }));
        var closed = await Get(await As("guard"), $"/api/security/cases/{id}");
        Assert.Equal(("Closed", "測試 auditor"), (closed.GetProperty("case").GetProperty("state").GetString(), closed.GetProperty("case").GetProperty("reviewedBy").GetProperty("name").GetString()));
        Assert.Equal(6, closed.GetProperty("notes").GetArrayLength());

        // What was judged does not come back, but more of it does.
        await Look();
        Assert.Single(await Cases());
        Clock.Offset += TimeSpan.FromMinutes(1);
        await Downloads("member", 51);
        await Look();
        Assert.Equal([("BulkDownloads", 51), ("BulkDownloads", 51)], (await Cases()).Select(Sort));
    }

    [Fact]
    public async Task Nobody_handles_a_case_about_themselves()
    {
        await Downloads("guard", 51);
        await Look();
        Assert.Empty(await Cases("guard"));
        var id = Id(Assert.Single(await Cases("auditor")));
        await Refused(404, "not_found", TryPost("guard", $"/api/security/cases/{id}/conclude", new { note = "沒事" }));
        await using var db = Db();
        Assert.False(await db.Notices.AnyAsync(n => n.PersonId == Ids["guard"] && n.Kind == NoticeKind.CaseOpened));
        Assert.True(await db.Notices.AnyAsync(n => n.PersonId == Ids["admin"] && n.Kind == NoticeKind.CaseOpened));
    }

    [Fact]
    public async Task Opening_files_in_the_editor_counts_like_downloading_them()
    {
        await using (var db = Db())
        {
            for (var i = 0; i < 51; i++)
                db.AuditEvents.Add(new() { At = Clock.GetUtcNow(), ActorId = Ids["member"], Action = "document.edit", Result = "ok", DocumentId = World.Budget.Id, Detail = JsonSerializer.SerializeToDocument(new { level = "L3" }) });
            await db.SaveChangesAsync();
        }
        await Look();
        var one = Assert.Single(await Cases());
        Assert.Equal(("BulkDownloads", 51), Sort(one));
        Assert.Equal("document.edit", (await Get(await As("guard"), $"/api/security/cases/{Id(one)}")).GetProperty("events")[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task A_policy_needs_two_people_and_applies_at_once_on_both_servers()
    {
        var (_, version) = await Publish("一般.txt", "x"u8.ToArray());
        async Task<HttpResponseMessage> Link(WebApplicationFactory<Program> host) => await (await SignedIn(host, "member")).PostAsJsonAsync($"/api/versions/{version}/download", new { });
        var second = Api();
        await Ok(Link(second));
        var strict = new { l1 = "Direct", l2 = "Purpose", l3 = "Approval", downloadMinutes = 60, bulkDownloads = 10, nightFrom = 20, nightTo = 7 };

        await Refused(403, "duty_required", TryPost("auditor", "/api/security/policies", new { terms = strict, reason = "x" }));
        await Refused(422, "bad_policy", TryPost("guard", "/api/security/policies", new { terms = new { l1 = "Approval", l2 = "Direct", l3 = "Direct", downloadMinutes = 15, bulkDownloads = 50, nightFrom = 22, nightTo = 6 }, reason = "x" }));
        var revision = (await Json(await TryPost("guard", "/api/security/policies", new { terms = strict, reason = "外洩事件後加強" }))).GetProperty("revision").GetInt32();
        await Refused(409, "policy_waiting", TryPost("admin", "/api/security/policies", new { terms = Terms, reason = "x" }));
        await Refused(403, "second_person", TryPost("guard", $"/api/security/policies/{revision}/decide", new { approve = true, note = "同意" }));
        await Ok(Link(second)); // Not yet.
        await Ok(TryPost("auditor", $"/api/security/policies/{revision}/decide", new { approve = true, note = "同意" }));
        foreach (var host in new[] { Main, second }) await Refused(422, "purpose_required", Link(host));
        await Downloads("member", 11);
        await Look(second);
        Assert.Equal(("BulkDownloads", 11), Sort(Assert.Single(await Cases())));

        // Turned down, and the one in force stays.
        revision = (await Json(await TryPost("guard", "/api/security/policies", new { terms = Terms, reason = "放寬" }))).GetProperty("revision").GetInt32();
        await Ok(TryPost("admin", $"/api/security/policies/{revision}/decide", new { approve = false, note = "維持" }));
        await Refused(422, "purpose_required", Link(Main));
        var all = await Get(await As("auditor"), "/api/security/policies");
        Assert.Equal("Purpose", all.GetProperty("current").GetProperty("l2").GetString());
        Assert.Equal(["Rejected", "Active"], all.GetProperty("history").EnumerateArray().Select(p => p.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task L4_can_never_be_direct()
    {
        var open = new { l1 = "Direct", l2 = "Direct", l3 = "Direct", l4 = "Direct", downloadMinutes = 15, bulkDownloads = 50, nightFrom = 22, nightTo = 6 };
        var revision = (await Json(await TryPost("guard", "/api/security/policies", new { terms = open, reason = "x" }))).GetProperty("revision").GetInt32();
        await Ok(TryPost("auditor", $"/api/security/policies/{revision}/decide", new { approve = true, note = "ok" }));
        var (l3, first) = await Publish("三級.txt", "x"u8.ToArray(), Level.L3);
        var (l4, second) = await Publish("四級.txt", "y"u8.ToArray(), Level.L4);
        await Ok((await As("member")).PostAsJsonAsync($"/api/versions/{first}/download", new { }));
        await Refused(403, "approval_required", (await As("member")).PostAsJsonAsync($"/api/versions/{second}/download", new { purpose = "x" }));
        Assert.Equal(("Direct", "Approval"), ((await Get(await As("member"), $"/api/documents/{l3}")).GetProperty("downloadRule").GetString(), (await Get(await As("member"), $"/api/documents/{l4}")).GetProperty("downloadRule").GetString()));
    }
}
