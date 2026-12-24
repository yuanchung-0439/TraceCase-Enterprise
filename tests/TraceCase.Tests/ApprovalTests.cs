using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

public class ApprovalTests(Fixture fixture) : ApprovalTest(fixture)
{
    static readonly (ApprovalState, int, Stage) Finished = (ApprovalState.Done, 1, Stage.Effective);

    async Task<Guid> Two(string mode)
    {
        await SecondManager();
        await Route(Notice, Step(mode: mode), Step("稽核", "Duty", duty: "Audit"));
        return await Submit("member", (await Draft(Notice)).Version);
    }

    async Task<int> Read(string who, Guid version)
    {
        var document = (await Version(version)).DocumentId;
        return (int)(await (await As(who)).GetAsync($"/api/documents/{document}")).StatusCode;
    }

    [Fact]
    public async Task All_mode_waits_for_everyone()
    {
        var id = await Two("All");
        await Ok(Approve("boss", id));
        Assert.Equal((ApprovalState.Open, 1, Stage.InReview), await Now(id));
        await Ok(Approve("hr", id));
        Assert.Equal((ApprovalState.Open, 2, Stage.InReview), await Now(id));
        await Ok(Approve("admin", id));
        Assert.Equal((ApprovalState.Done, 2, Stage.Effective), await Now(id));
    }

    [Fact]
    public async Task Any_mode_moves_on_after_one()
    {
        var id = await Two("Any");
        await Ok(Approve("hr", id));
        Assert.Equal((ApprovalState.Open, 2, Stage.InReview), await Now(id));
        await Refused(409, "not_your_turn", Approve("boss", id));
    }

    [Fact]
    public async Task Two_people_approving_at_once_move_the_case_one_step()
    {
        var id = await Two("Any");
        await Confirm("boss");
        await Confirm("hr");
        var (boss, hr) = (await As("boss"), await As("hr"));
        var codes = await Task.WhenAll(Enumerable.Range(0, 50).Select(async i =>
            (int)(await (i % 2 == 0 ? boss : hr).PostAsJsonAsync($"/api/approvals/{id}/approve", new { comment = "同意" })).StatusCode));
        Assert.Equal((1, 49), (codes.Count(c => c == 204), codes.Count(c => c == 409)));
        Assert.Equal((ApprovalState.Open, 2, Stage.InReview), await Now(id));
        Assert.Single((await Case(id)).Steps.SelectMany(s => s.Seats).SelectMany(s => s.Decisions));
    }

    [Fact]
    public async Task Approving_twice_counts_once()
    {
        var id = await Two("All");
        await Ok(Approve("boss", id));
        await Refused(409, "already_decided", Approve("boss", id));
        // Not even for someone else's seat: two approvals by one person are not two people.
        await Delegate("hr", "boss");
        await Refused(409, "already_decided", Approve("boss", id));
        Assert.Equal((ApprovalState.Open, 1, Stage.InReview), await Now(id));
    }

    [Fact]
    public async Task Requester_cannot_approve_even_as_a_delegate()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Refused(403, "self_approval", Approve("member", id));
        await Delegate("boss", "member");
        await Refused(403, "self_approval", Approve("member", id));
        await Refused(403, "self_approval", Act("member", id, "return", new { comment = "x" }));
    }

    [Theory]
    [InlineData(-2, -1, 404)]
    [InlineData(1, 2, 404)]
    [InlineData(-1, 0, 204)]
    [InlineData(0, 1, 204)]
    public async Task Delegate_works_only_inside_the_dates_and_is_recorded(int first, int last, int expected)
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Delegate("boss", "hrboss", first, last);
        Assert.Equal(expected, (int)(await Approve("hrboss", id)).StatusCode);
        if (expected != 204) return;
        var decision = Assert.Single((await Case(id)).Steps.Single().Seats.Single().Decisions);
        Assert.Equal((Ids["hrboss"], (Guid?)Ids["boss"], Verdict.Approved, Digest), (decision.PersonId, decision.OnBehalfOfId, decision.Verdict, decision.Sha256));
    }

    [Fact]
    public async Task A_delegate_without_the_duty_cannot_sign_a_duty_step()
    {
        await Route(Notice, Step("稽核", "Duty", duty: "Audit"));
        var draft = await Draft(Notice);
        var id = await Submit("member", draft.Version);
        await Delegate("admin", "hrboss");
        await Refused(404, "not_found", Approve("hrboss", id));
        Assert.Equal(404, await Read("hrboss", draft.Version));
        await Sql($"update people set duties = {(int)Duty.Audit} where id = '{Ids["hrboss"]}'");
        await Ok(Approve("hrboss", id));
    }

    [Fact]
    public async Task Changed_digest_voids_the_case()
    {
        var draft = await Draft(Notice);
        var id = await Submit("member", draft.Version);
        await Sql($"update versions set sha256 = '{new string('b', 64)}' where id = '{draft.Version}'");
        await Refused(409, "content_changed", Approve("boss", id));
        Assert.Equal((ApprovalState.Returned, 1, Stage.Draft), await Now(id));
        Assert.Empty((await Case(id)).Steps.Single().Seats.Single().Decisions);
    }

    [Fact]
    public async Task Return_to_an_earlier_step_reopens_only_later_seats()
    {
        await Route(Notice, Step("一", "Person", personId: Ids["boss"]), Step("二", "Person", personId: Ids["hr"]), Step("三", "Person", personId: Ids["hrboss"]));
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Ok(Approve("boss", id));
        await Ok(Approve("hr", id));
        await Refused(422, "bad_step", Act("hrboss", id, "return", new { toStep = 3, comment = "請再看" }));
        await Refused(422, "bad_text", Act("hrboss", id, "return", new { toStep = 2, comment = " " }));
        await Ok(Act("hrboss", id, "return", new { toStep = 2, comment = "請再看" }));
        Assert.Equal((ApprovalState.Open, 2, Stage.InReview), await Now(id));
        await Refused(409, "not_your_turn", Approve("hrboss", id));
        await Refused(409, "already_decided", Approve("boss", id)); // The first step still stands.
        await Ok(Approve("hr", id));
        await Ok(Approve("hrboss", id));
        Assert.Equal((ApprovalState.Done, 3, Stage.Effective), await Now(id));
        Assert.Equal(5, (await Case(id)).Steps.SelectMany(s => s.Seats).SelectMany(s => s.Decisions).Count()); // Nothing is erased.
    }

    [Fact]
    public async Task Return_to_requester_and_withdraw_put_the_version_back_to_draft()
    {
        var draft = await Draft(Notice);
        var first = await Submit("member", draft.Version);
        await Refused(409, "bad_stage", TrySubmit("member", draft.Version)); // One case at a time.
        await Ok(Act("boss", first, "return", new { comment = "第 3 條要改" })); // Needs no password.
        Assert.Equal((ApprovalState.Returned, 1, Stage.Draft), await Now(first));
        await Refused(409, "case_closed", Approve("boss", first));

        var second = await Submit("member", draft.Version);
        await Refused(403, "requester_only", Act("boss", second, "withdraw"));
        await Ok(Act("member", second, "withdraw"));
        Assert.Equal((ApprovalState.Withdrawn, 1, Stage.Draft), await Now(second));
        await Refused(409, "case_closed", Act("member", second, "withdraw"));
        await Ok(Approve("boss", await Submit("member", draft.Version)));
    }

    [Fact]
    public async Task Transfer_and_added_signer_follow_the_same_rules()
    {
        await Route(Notice, Step(), Step("稽核", "Duty", duty: "Audit"));
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Sql($"update people set active = false where id = '{Ids["clerk"]}'");
        foreach (var (verb, person) in new[] { ("transfer", "member"), ("transfer", "admin"), ("transfer", "boss"), ("transfer", "clerk"), ("add", "member"), ("add", "admin"), ("add", "boss"), ("add", "clerk") })
            await Refused(422, "bad_signer", Act("boss", id, verb, new { personId = Ids[person], comment = "請協助" }));
        await Refused(409, "not_your_turn", Act("admin", id, "transfer", new { personId = Ids["hr"], comment = "請協助" }));

        await Ok(Act("boss", id, "transfer", new { personId = Ids["hrboss"], comment = "出差" }));
        await Refused(409, "not_your_turn", Approve("boss", id));
        await Ok(Approve("hrboss", id));
        // The audit step may only go to someone with that duty.
        await Refused(422, "bad_signer", Act("admin", id, "transfer", new { personId = Ids["hr"], comment = "請協助" }));
        await Sql($"update people set duties = {(int)Duty.Audit} where id = '{Ids["hr"]}'");
        await Ok(Act("admin", id, "transfer", new { personId = Ids["hr"], comment = "請協助" }));
        await Ok(Approve("hr", id));
        Assert.Equal((ApprovalState.Done, 2, Stage.Effective), await Now(id));
    }

    [Fact]
    public async Task Added_signer_is_required_even_in_any_mode()
    {
        await SecondManager();
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Ok(Act("boss", id, "add", new { personId = Ids["hrboss"] }));
        await Ok(Approve("hr", id));
        Assert.Equal((ApprovalState.Open, 1, Stage.InReview), await Now(id));
        // Handing the seat on keeps it required.
        await Ok(Act("hrboss", id, "transfer", new { personId = Ids["clerk"], comment = "由會計確認" }));
        await Ok(Approve("clerk", id));
        Assert.Equal(Finished, await Now(id));
    }

    [Fact]
    public async Task An_added_signer_alone_is_not_enough()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Ok(Act("boss", id, "add", new { personId = Ids["hrboss"] }));
        await Ok(Approve("hrboss", id));
        Assert.Equal((ApprovalState.Open, 1, Stage.InReview), await Now(id));
        await Ok(Approve("boss", id));
        Assert.Equal(Finished, await Now(id));
    }

    [Fact]
    public async Task Disabled_signer_can_be_replaced_by_records_staff()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        var seat = (await Case(id)).Steps.Single().Seats.Single().Id;
        await Sql($"update people set active = false where id = '{Ids["boss"]}'");
        async Task<HttpResponseMessage> Reassign(string who, string to) =>
            await (await As(who)).PostAsJsonAsync($"/api/admin/seats/{seat}/reassign", new { personId = Ids[to], note = "原簽核人離職" });
        await Refused(403, "duty_required", Reassign("member", "hrboss"));
        await Refused(403, "self_change", Reassign("admin", "admin"));
        await Refused(422, "bad_signer", Reassign("admin", "member"));
        await Ok(Reassign("admin", "hrboss"));
        await Refused(409, "seat_closed", Reassign("admin", "hr"));
        await Ok(Approve("hrboss", id));
        Assert.Equal(Finished, await Now(id));
    }

    [Fact]
    public async Task Records_staff_cannot_choose_who_approves_their_own_case()
    {
        await Sql($"update people set duties = {(int)Duty.Records} where id = '{Ids["member"]}'");
        var id = await Submit("member", (await Draft(Notice)).Version);
        var seat = (await Case(id)).Steps.Single().Seats.Single().Id;
        await Refused(403, "self_approval", (await As("member")).PostAsJsonAsync($"/api/admin/seats/{seat}/reassign", new { personId = Ids["hr"], note = "x" }));
    }

    [Fact]
    public async Task Someone_else_gets_404()
    {
        var id = await Submit("member", (await Draft(Policy)).Version);
        await using (var db = Db())
        {
            db.Add(World.Grant(World.FinanceSpace, Core.Access.PrincipalKind.Person, Ids["hr"], Core.Access.SpaceRole.Viewer));
            await db.SaveChangesAsync();
        }
        foreach (var who in new[] { "hrboss", "hr" }) // hr can read the space, but not the case.
        {
            await Refused(404, "not_found", (await As(who)).GetAsync($"/api/approvals/{id}"));
            foreach (var verb in new[] { "approve", "return", "withdraw", "transfer", "add" })
                await Refused(404, "not_found", Act(who, id, verb, new { comment = "x", personId = Ids["hr"] }));
        }
        foreach (var who in new[] { "member", "boss", "clerk", "admin" }) // Requester, signer, editor, records.
            Assert.Equal(id, (await Get(await As(who), $"/api/approvals/{id}")).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Signer_loses_reading_when_the_step_ends()
    {
        await Route(Notice, Step("一", "Person", personId: Ids["hrboss"]), Step("二"));
        var draft = await Draft(Notice);
        Assert.Equal(404, await Read("hrboss", draft.Version));
        var id = await Submit("member", draft.Version);
        Assert.Equal(200, await Read("hrboss", draft.Version));
        // Reading ends with the step, so a copy to keep is not part of it.
        await Refused(403, "reading_only", (await As("hrboss")).PostAsJsonAsync($"/api/versions/{draft.Version}/download", new { purpose = "x" }));
        Assert.DoesNotContain("download", (await Get(await As("hrboss"), $"/api/documents/{draft.Document}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        await Ok(Approve("hrboss", id));
        Assert.Equal(404, await Read("hrboss", draft.Version));
    }

    [Fact]
    public async Task Signer_sees_only_the_version_in_the_case()
    {
        await Route(Notice, Step("一", "Person", personId: Ids["hrboss"]));
        var (document, first) = await Draft(Notice);
        await using (var db = Db())
        {
            await db.Versions.Where(v => v.Id == first).ExecuteUpdateAsync(s => s.SetProperty(v => v.Stage, Stage.Effective).SetProperty(v => v.EffectiveOn, Today));
            await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(s => s.SetProperty(d => d.CurrentVersion, 2));
            db.Add(new Core.Documents.Version { DocumentId = document, Number = 2, Size = 1, Level = Level.L2, Safety = Safety.Available, Sha256 = Digest, UploadedById = Ids["member"] });
            await db.SaveChangesAsync();
            await Refused(422, "not_latest", TrySubmit("member", first));
            await Submit("member", await db.Versions.Where(v => v.DocumentId == document && v.Number == 2).Select(v => v.Id).SingleAsync());
        }
        var seen = (await Get(await As("hrboss"), $"/api/documents/{document}")).GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("number").GetInt32());
        Assert.Equal([2], seen.ToArray());
    }

    [Fact]
    public async Task Decisions_cannot_be_changed_or_deleted()
    {
        await Ok(Approve("boss", await Submit("member", (await Draft(Notice)).Version)));
        foreach (var sql in new[] { "update decisions set comment = 'x'", "delete from decisions", "truncate decisions" })
            Assert.Contains("append-only", (await Assert.ThrowsAsync<PostgresException>(() => Sql(sql))).MessageText);
    }

    [Fact]
    public async Task The_page_shows_the_route_the_decisions_and_what_this_person_may_do()
    {
        var id = await Submit("member", (await Draft(Policy)).Version, terms: new { effectiveOn = Today.AddDays(3) });
        async Task<string> Actions(string who) => string.Join(",", (await Get(await As(who), $"/api/approvals/{id}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(("withdraw", "approve,return,transfer,add", "reassign", ""), (await Actions("member"), await Actions("boss"), await Actions("admin"), await Actions("clerk")));
        await Ok(Approve("boss", id));
        var view = await Get(await As("admin"), $"/api/approvals/{id}");
        Assert.Matches("^20\\d\\d-0{5}\\d$", view.GetProperty("number").GetString());
        Assert.Equal("測試 boss", view.GetProperty("steps")[0].GetProperty("seats")[0].GetProperty("decisions")[0].GetProperty("person").GetProperty("name").GetString());
        Assert.Equal("approve,return,transfer,add,reassign", await Actions("admin"));
        await Ok(Approve("admin", id));
        Assert.Equal(Today.AddDays(3), (await Version((await Case(id)).VersionId)).EffectiveOn);
        await Refused(422, "bad_terms", TrySubmit("member", (await Draft(Policy)).Version, terms: new { effectiveOn = Today.AddDays(-1) }));
        await Refused(422, "bad_terms", TrySubmit("member", (await Draft(Policy)).Version, terms: new { effectiveOn = "soon" }));
    }

    [Fact]
    public async Task Due_date_skips_the_weekend()
    {
        // Friday 26 March 2027, 09:00 in Taipei.
        Clock.Offset = new DateTimeOffset(2027, 3, 26, 9, 0, 0, TimeSpan.FromHours(8)) - DateTimeOffset.UtcNow;
        var due = (await Case(await Submit("member", (await Draft(Notice)).Version))).DueAt!.Value;
        Assert.Equal(new DateTimeOffset(2027, 3, 30, 18, 0, 0, TimeSpan.FromHours(8)), due); // Two working days: Monday, Tuesday.
    }
}
