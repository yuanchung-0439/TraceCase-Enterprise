using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TraceCase.Core.Directory;

namespace TraceCase.Tests;

/// <summary>"admin" asks. "guard" and "auditor" may agree. "chen" has no duty.</summary>
public class AccountChangeTests(Fixture fixture) : ApiTest(fixture)
{
    const string Changes = "/api/admin/account-changes", Next = "a new temporary one";
    HttpClient admin = null!, guard = null!, auditor = null!, chen = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Person("admin", Duty.PlatformAdmin);
        await Person("guard", Duty.Security);
        await Person("auditor", Duty.Audit);
        await Person("chen");
        var api = Api();
        (admin, guard, auditor, chen) = (await SignedIn(api, "admin"), await SignedIn(api, "guard"), await SignedIn(api, "auditor"), await SignedIn(api, "chen"));
    }

    async Task<JsonElement> Row(string who) => (await Get(admin, $"/api/admin/people?q={who}")).GetProperty("items").EnumerateArray().Single(p => p.GetProperty("login").GetString() == who);
    async Task<HttpResponseMessage> Try(string who, object change)
    {
        var row = await Row(who);
        return await Send(admin, HttpMethod.Patch, $"/api/admin/people/{row.GetProperty("id").GetGuid()}", change, row.GetProperty("revision").GetUInt32());
    }
    async Task<Guid> Ask(string who, object change)
    {
        Assert.True((await Json(await Try(who, change))).GetProperty("waiting").GetBoolean());
        return Waiting(await Get(admin, Changes)).Single(c => c.GetProperty("login").GetString() == who).GetProperty("id").GetGuid();
    }
    static IEnumerable<JsonElement> Waiting(JsonElement all) => all.EnumerateArray().Where(c => c.GetProperty("state").GetString() == "Waiting");
    static Task<HttpResponseMessage> Decide(HttpClient who, Guid id, bool approve = true) => who.PostAsJsonAsync($"{Changes}/{id}/decide", new { approve, note = "已向本人確認" });
    async Task<string> Duties(string who) => string.Join(",", (await Row(who)).GetProperty("duties").EnumerateArray().Select(d => d.GetString()));
    static async Task Done(Task<HttpResponseMessage> call) => Assert.Equal(HttpStatusCode.NoContent, (await call).StatusCode);

    [Fact]
    public async Task A_duty_counts_only_after_a_second_person_agrees()
    {
        var id = await Ask("chen", new { duties = new[] { "Audit" } });
        Assert.Equal("", await Duties("chen"));
        await Refused(403, "duty_required", chen.GetAsync("/api/audit/chain"));
        await Refused(403, "duty_required", Decide(chen, id));
        await Refused(403, "second_person", Decide(admin, id));
        await Done(Decide(guard, id));
        Assert.Equal("Audit", await Duties("chen"));
        Assert.False((await Row("chen")).GetProperty("waiting").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await chen.GetAsync("/api/audit/chain")).StatusCode);
        await Refused(409, "wrong_state", Decide(auditor, id));
    }

    [Fact]
    public async Task A_new_account_starts_without_the_duties_it_was_asked_for()
    {
        var made = await Json(await admin.PostAsJsonAsync("/api/admin/people", new { login = "made-up", name = "新人", password = "temporary password", duties = new[] { "PlatformAdmin", "Security" } }));
        Assert.Equal((0, true), (made.GetProperty("duties").GetArrayLength(), made.GetProperty("waiting").GetBoolean()));
        // Otherwise the new account could agree to the next one.
        var owner = await SignedIn(Api(), "made-up", "temporary password");
        await Done(owner.PostAsJsonAsync("/api/auth/password", new { current = "temporary password", next = Next }));
        await Refused(403, "duty_required", owner.GetAsync(Changes));
        await Done(Decide(auditor, Waiting(await Get(auditor, Changes)).Single().GetProperty("id").GetGuid()));
        Assert.Equal("PlatformAdmin,Security", await Duties("made-up"));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("subject")]
    public async Task Nobody_takes_over_an_account_that_decides(string what)
    {
        var id = await Ask("guard", what == "password" ? new { password = Next } : new { issuer = "https://login.company.test", subject = "someone-else" });
        await SignedIn(Api(), "guard"); // Nothing has changed for its owner.
        var shown = await Get(auditor, Changes);
        Assert.DoesNotContain("hash", shown.ToString(), StringComparison.OrdinalIgnoreCase);
        await Refused(403, "second_person", Decide(guard, id)); // It could be the administrator.
        await Done(Decide(auditor, id));
        await using var db = Db();
        var person = db.People.Single(p => p.Login == "guard");
        if (what == "password")
        {
            await Refused(401, "signed_out", guard.GetAsync("/api/me"));
            Assert.True(person.PasswordTemporary);
            await SignedIn(Api(), "guard", Next);
        }
        else Assert.Equal("someone-else", person.Subject);
        Assert.Null(db.AccountChanges.Single().PasswordHash); // Not kept longer than needed.
        Assert.DoesNotContain(Next, string.Join("", db.AuditEvents.ToList().Select(e => e.Detail?.RootElement.ToString())));
    }

    [Fact]
    public async Task Its_owner_can_refuse_and_whoever_asked_can_withdraw()
    {
        await Done(Decide(guard, await Ask("guard", new { password = Next }), approve: false));
        await SignedIn(Api(), "guard");
        await Done(Decide(admin, await Ask("chen", new { duties = new[] { "Audit" } }), approve: false));
        Assert.Equal("", await Duties("chen"));
        await Ask("chen", new { duties = new[] { "Records" } });
    }

    [Fact]
    public async Task Taking_a_duty_away_needs_nobody_else()
    {
        await Ask("guard", new { duties = new[] { "Records" }, name = "吳建宏" });
        Assert.Equal(("", "吳建宏"), (await Duties("guard"), (await Row("guard")).GetProperty("name").GetString()));
        await Refused(403, "duty_required", guard.GetAsync(Changes));
    }

    [Fact]
    public async Task The_first_one_needs_nobody_and_there_is_no_way_back_to_that()
    {
        await Sql("update people set duties = 0 where login in ('guard', 'auditor')");
        await Json(await Try("guard", new { duties = new[] { "Security" } })); // A new installation.
        Assert.Equal("Security", await Duties("guard"));
        await Refused(409, "last_decider", Try("guard", new { duties = Array.Empty<string>() }));
        await Refused(409, "nobody_to_agree", Try("guard", new { password = Next }));
        await Json(await Try("guard", new { active = false })); // Somebody who leaves is out at once.
        await Refused(409, "nobody_to_agree", Try("chen", new { duties = new[] { "Security" } }));
        // What the server's own command does.
        await Person("second", Duty.PlatformAdmin);
        await Done(Decide(await SignedIn(Api(), "second"), await Ask("chen", new { duties = new[] { "Security" } })));
        Assert.Equal("Security", await Duties("chen"));
    }

    [Fact]
    public async Task One_change_waits_at_a_time_and_the_account_stays_as_it_was_when_they_agreed()
    {
        await Ask("chen", new { duties = new[] { "Audit" } });
        await Refused(409, "change_waiting", Try("chen", new { duties = new[] { "Records" } }));
        await Refused(409, "change_waiting", Try("chen", new { password = Next })); // Or the administrator could enter just before it counts.
        Assert.Equal(HttpStatusCode.OK, (await Try("chen", new { name = "陳" })).StatusCode);
    }

    [Fact]
    public async Task A_closed_account_gets_nothing_and_two_answers_count_once()
    {
        var id = await Ask("chen", new { duties = new[] { "Audit" } });
        await Json(await Try("chen", new { active = false }));
        await Refused(409, "account_closed", Decide(guard, id));
        await Json(await Try("chen", new { active = true }));
        var answers = await Task.WhenAll(Decide(guard, id), Decide(auditor, id, approve: false));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
    }
}
