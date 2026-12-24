using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

public class RouteTests(Fixture fixture) : ApprovalTest(fixture)
{
    async Task<HttpResponseMessage> Preview(string who, Guid version, string? amount = null) =>
        await (await As(who)).GetAsync($"/api/approvals/preview-route?kind=Publish&versionId={version}{(amount is null ? "" : "&amount=" + amount)}");

    async Task<int> Cases()
    {
        await using var db = Db();
        return await db.Approvals.CountAsync();
    }

    [Fact]
    public async Task Default_routes_are_the_ones_agreed()
    {
        Assert.Equal("boss | admin", await People(await Submit("member", (await Draft(Policy)).Version)));
        Assert.Equal("boss", await People(await Submit("member", (await Draft(Notice)).Version)));
        var routes = (await Get(await As("admin"), "/api/admin/routes")).EnumerateArray()
            .Select(r => $"{r.GetProperty("kind")} {(r.GetProperty("type").ValueKind == JsonValueKind.Null ? r.GetProperty("level").ToString() : r.GetProperty("type").GetProperty("name").GetString())}: "
                + string.Join(" → ", r.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("name").GetString())));
        Assert.Equal(new[] { "Destroy : 文管", "Download : 直屬主管", "External L2: 部門主管", "External L3: 部門主管 → 資安", "LowerLevel : 直屬主管 → 資安",
            "Publish 公告: 直屬主管", "Publish 制度: 直屬主管 → 稽核", "Publish 內部表單: 直屬主管" }.Order(StringComparer.Ordinal), routes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Manager_who_submits_goes_to_the_parent_department()
    {
        await using (var db = Db())
        {
            await db.Positions.Where(p => p.PersonId == Ids["clerk"]).ExecuteDeleteAsync();
            db.Add(World.Seat(Ids["clerk"], World.Accounting, manager: true));
            await db.SaveChangesAsync();
        }
        Assert.Equal("boss", await People(await Submit("clerk", (await Draft(Notice, "clerk")).Version)));
        // Nobody manages the sub-department now, so its people also go one level up.
        await Sql("update positions set is_manager = false where person_id = '" + Ids["clerk"] + "'");
        Assert.Equal("boss", await People(await Submit("clerk", (await Draft(Notice, "clerk")).Version)));
    }

    [Fact]
    public async Task Missing_approver_is_refused_before_submission()
    {
        var draft = await Draft(Notice, "boss");
        var response = await TrySubmit("boss", draft.Version);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((422, "no_approver"), ((int)response.StatusCode, problem.GetProperty("code").GetString()));
        Assert.Contains("直屬主管", problem.GetProperty("detail").GetString());
        await Refused(422, "no_approver", Preview("boss", draft.Version));
        Assert.Equal((0, Stage.Draft), (await Cases(), (await Version(draft.Version)).Stage));
    }

    [Fact]
    public async Task Disabled_and_former_managers_are_not_chosen()
    {
        await SecondManager("hr");
        await SecondManager("hrboss");
        await Sql($"update people set active = false where id = '{Ids["boss"]}'; update positions set \"to\" = '2021-01-01' where person_id = '{Ids["hr"]}' and is_manager");
        Assert.Equal("hrboss", await People(await Submit("member", (await Draft(Notice)).Version)));
    }

    [Fact]
    public async Task Same_person_never_sits_in_two_steps()
    {
        await SecondManager();
        await Route(Notice, Step("指定", "Person", personId: Ids["boss"]), Step("主管"));
        Assert.Equal("boss | hr", await People(await Submit("member", (await Draft(Notice)).Version)));
        await Route(Notice, Step("主管"), Step("指定", "Person", personId: Ids["boss"]));
        await Refused(422, "no_approver", TrySubmit("member", (await Draft(Notice)).Version));
    }

    [Theory]
    [InlineData(Level.L2, 99, "boss")]
    [InlineData(Level.L2, 100, "boss | admin")]
    [InlineData(Level.L3, 99, "boss | admin")]
    public async Task Step_with_a_level_or_amount_condition_is_skipped_below_it(Level level, int amount, string expected)
    {
        await Route(Notice, Step(), Step("稽核", "Duty", duty: "Audit", fromLevel: "L3", fromAmount: 100));
        var draft = await Draft(Notice, level: level);
        await Refused(422, "amount_required", TrySubmit("member", draft.Version)); // Leaving it out must not skip a signer.
        Assert.Equal(expected, await People(await Submit("member", draft.Version, amount)));
    }

    [Fact]
    public async Task Department_manager_follows_the_documents_space()
    {
        await Route(Notice, Step("部門主管", "DepartmentManager"));
        Assert.Equal("boss", await People(await Submit("member", (await Draft(Notice)).Version)));
        // Accounting has no manager of its own.
        Assert.Equal("boss", await People(await Submit("clerk", (await Draft(Notice, "clerk", space: World.AccountingSpace)).Version)));
        var project = (await Json(await (await As("hr")).PostAsJsonAsync("/api/spaces", new { kind = "Project", name = "搬遷" }))).GetProperty("id").GetGuid();
        await using var db = Db();
        var space = await db.Spaces.SingleAsync(s => s.Id == project);
        db.Add(World.Grant(space, Core.Access.PrincipalKind.Person, Ids["member"], Core.Access.SpaceRole.Editor));
        await db.SaveChangesAsync();
        Assert.Equal("hr", await People(await Submit("member", (await Draft(Notice, space: space)).Version)));
    }

    [Fact]
    public async Task Route_is_frozen_when_the_organization_changes()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Sql($"update positions set department_id = '{World.Hr.Id}' where person_id = '{Ids["boss"]}'");
        await Route(Notice, Step("稽核", "Duty", duty: "Audit"));
        Assert.Equal("boss", await People(id));
        await Ok(Approve("boss", id));
    }

    [Fact]
    public async Task Preview_route_matches_the_submitted_route()
    {
        var draft = await Draft(Policy);
        var preview = await Json(await Preview("member", draft.Version));
        Assert.Equal("直屬主管:測試 boss | 稽核:測試 admin", string.Join(" | ", preview.EnumerateArray().Select(s =>
            s.GetProperty("name").GetString() + ":" + string.Join(",", s.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString())))));
        Assert.Equal("boss | admin", await People(await Submit("member", draft.Version)));
        await Refused(404, "not_found", Preview("hrboss", draft.Version));
    }

    [Fact]
    public async Task Routes_that_could_approve_by_themselves_or_name_nobody_are_refused()
    {
        await Refused(422, "bad_route", SetRoute(Notice));
        await Refused(422, "bad_route", SetRoute(Notice, Step(fromLevel: "L3")));
        await Refused(422, "bad_route", SetRoute(Notice, Step(who: "Person")));
        await Refused(422, "bad_route", SetRoute(Notice, Step(who: "Duty")));
        await Refused(422, "bad_route", SetRoute(Notice, Step(who: "Duty", duty: "None")));
        await Refused(422, "bad_route", SetRoute(Notice, Step(who: "Person", personId: Guid.NewGuid())));
        await Refused(403, "duty_required", (await As("boss")).GetAsync("/api/admin/routes"));
        await Refused(412, "stale", (await As("admin")).PutAsJsonAsync("/api/admin/routes",
            new { kind = "Publish", typeId = Notice.Id, level = (string?)null, steps = new[] { Step() }, revision = 1u }));
    }
}
