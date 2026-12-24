using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Directory;

namespace TraceCase.Tests;

public class OrganizationTests(Fixture fixture) : ApiTest(fixture)
{
    static uint Rev(JsonElement e) => e.GetProperty("revision").GetUInt32();
    static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    async Task<HttpClient> Admin()
    {
        await Person("admin", Duty.PlatformAdmin);
        return await SignedIn(Api(), "admin");
    }

    static async Task<JsonElement> Department(HttpClient admin, string code, Guid? parentId = null) =>
        await Json(await admin.PostAsJsonAsync("/api/admin/departments", new { code, name = "部門 " + code, parentId }));

    static object Position(JsonElement department, string kind = "Primary", bool isManager = false, string from = "2020-01-01", string? to = null) =>
        new { departmentId = Id(department), kind, isManager, from, to };

    [Fact]
    public async Task One_person_can_hold_primary_and_acting_positions()
    {
        var admin = await Admin();
        var (finance, legal) = (await Department(admin, "FIN"), await Department(admin, "LAW"));
        var person = await Json(await admin.PostAsJsonAsync("/api/admin/people", new { login = "Chen", name = "陳會計", password = "temporary password" }));
        var path = $"/api/admin/people/{Id(person)}/positions";

        await Refused(422, "primary_position", Send(admin, HttpMethod.Put, path, new[] { Position(legal, "Acting") }, Rev(person)));
        await Refused(422, "primary_position", Send(admin, HttpMethod.Put, path, new[] { Position(finance), Position(legal) }, Rev(person)));
        await Refused(422, "position_dates", Send(admin, HttpMethod.Put, path, new[] { Position(finance, from: "2026-02-01", to: "2026-01-01") }, Rev(person)));
        await Json(await Send(admin, HttpMethod.Put, path, new[] { Position(finance), Position(legal, "Acting", true) }, Rev(person)));

        var chen = await SignedIn(Api(), "chen", "temporary password");
        var positions = (await Get(chen, "/api/me")).GetProperty("positions").EnumerateArray().ToList();
        Assert.Equal(["部門 FIN", "部門 LAW"], positions.Select(p => p.GetProperty("departmentName").GetString()));
        Assert.Equal([false, true], positions.Select(p => p.GetProperty("isManager").GetBoolean()));
    }

    [Fact]
    public async Task A_department_cannot_become_its_own_descendant()
    {
        var admin = await Admin();
        var a = await Department(admin, "A");
        var b = await Department(admin, "B", Id(a));
        var c = await Department(admin, "C", Id(b));
        await Refused(422, "department_cycle", Send(admin, HttpMethod.Patch, $"/api/admin/departments/{Id(a)}", new { code = "A", name = "A", parentId = Id(c) }, Rev(a)));
        await Refused(422, "department_cycle", Send(admin, HttpMethod.Patch, $"/api/admin/departments/{Id(a)}", new { code = "A", name = "A", parentId = Id(a) }, Rev(a)));
        await Json(await Send(admin, HttpMethod.Patch, $"/api/admin/departments/{Id(c)}", new { code = "C", name = "C", parentId = Id(a) }, Rev(c)));
        await Refused(409, "duplicate", admin.PostAsJsonAsync("/api/admin/departments", new { code = "a", name = "重複" }));
    }

    [Fact]
    public async Task Administrators_cannot_change_their_own_authority()
    {
        var admin = await Admin();
        var finance = await Department(admin, "FIN");
        var me = (await Get(admin, "/api/admin/people?q=admin")).GetProperty("items")[0];
        await Refused(403, "self_change", Send(admin, HttpMethod.Patch, $"/api/admin/people/{Id(me)}", new { duties = new[] { "PlatformAdmin", "Security" } }, Rev(me)));
        await Refused(403, "self_change", Send(admin, HttpMethod.Patch, $"/api/admin/people/{Id(me)}", new { active = false }, Rev(me)));
        await Refused(403, "self_change", Send(admin, HttpMethod.Put, $"/api/admin/people/{Id(me)}/positions", new[] { Position(finance) }, Rev(me)));
        await Json(await Send(admin, HttpMethod.Patch, $"/api/admin/people/{Id(me)}", new { name = "平台管理員" }, Rev(me)));
    }

    [Fact]
    public async Task A_stale_edit_is_rejected()
    {
        var admin = await Admin();
        var person = await Json(await admin.PostAsJsonAsync("/api/admin/people", new { login = "chen", name = "陳", password = "temporary password" }));
        var path = $"/api/admin/people/{Id(person)}";
        var updated = await Json(await Send(admin, HttpMethod.Patch, path, new { duties = new[] { "Audit" } }, Rev(person)));
        await Refused(412, "stale", Send(admin, HttpMethod.Patch, path, new { name = "舊畫面" }, Rev(person)));
        await Refused(428, "revision_required", Send(admin, HttpMethod.Patch, path, new { name = "無版本" }));
        var finance = await Department(admin, "FIN");
        var moved = await Json(await Send(admin, HttpMethod.Put, path + "/positions", new[] { Position(finance) }, Rev(updated)));
        await Refused(412, "stale", Send(admin, HttpMethod.Put, path + "/positions", new[] { Position(finance) }, Rev(updated)));
        Assert.NotEqual(Rev(updated), Rev(moved));
    }

    [Fact]
    public async Task Only_platform_admins_manage_people_and_every_change_is_recorded()
    {
        await Person("audit", Duty.Audit | Duty.Security);
        var other = await SignedIn(Api(), "audit");
        await Refused(403, "duty_required", other.GetAsync("/api/admin/people"));
        await Refused(401, "signed_out", Browser(Api()).GetAsync("/api/admin/people"));

        var admin = await Admin();
        await Json(await admin.PostAsJsonAsync("/api/admin/people", new { login = "chen", name = "陳", password = "temporary password" }));
        await Refused(422, "weak_password", admin.PostAsJsonAsync("/api/admin/people", new { login = "wu", name = "吳", password = "short" }));
        await using var db = Db();
        var row = await db.AuditEvents.SingleAsync(e => e.Action == "person.create");
        Assert.DoesNotContain("temporary password", row.Detail!.RootElement.ToString());
        Assert.True((await db.People.SingleAsync(p => p.Login == "chen")).PasswordTemporary);
    }

    [Fact]
    public async Task Resetting_a_password_ends_that_persons_sessions()
    {
        var admin = await Admin();
        await Person("chen");
        var chen = await SignedIn(Api(), "chen");
        var person = (await Get(admin, "/api/admin/people?q=chen")).GetProperty("items")[0];
        await Json(await Send(admin, HttpMethod.Patch, $"/api/admin/people/{Id(person)}", new { password = "a new temporary one" }, Rev(person)));
        await Refused(401, "signed_out", chen.GetAsync("/api/me"));
    }
}
