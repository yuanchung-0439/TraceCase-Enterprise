using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Directory;
using TraceCase.Core.Spaces;

namespace TraceCase.Tests;

public class SpaceTests(Fixture fixture) : ApiTest(fixture)
{
    World world = null!;
    WebApplicationFactory<Program> api = null!;
    readonly Dictionary<string, Guid> ids = [];

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        world = await World.Build(db, async (login, duties) => { var p = await Person(login, duties); ids[login] = p.Id; return p; });
        api = Api();
    }

    static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();
    static uint Rev(JsonElement e) => e.GetProperty("revision").GetUInt32();
    static List<string?> Names(JsonElement list) => [.. list.EnumerateArray().Select(x => x.GetProperty("name").GetString())];

    Task<JsonElement> Folder(HttpClient client, string name, Guid? parentId = null) => Json(client.PostAsJsonAsync("/api/folders", new { spaceId = world.FinanceSpace.Id, parentId, name }).Result);

    [Fact]
    public async Task A_department_space_starts_with_members_as_editors_and_managers_as_managers()
    {
        var admin = await SignedIn(api, "admin");
        var legal = await Json(await admin.PostAsJsonAsync("/api/admin/departments", new { code = "LAW", name = "法務部" }));
        await Refused(403, "duty_required", (await SignedIn(api, "boss")).PostAsJsonAsync("/api/spaces", new { kind = "Department", name = "法務部", departmentId = Id(legal) }));
        var space = await Json(await admin.PostAsJsonAsync("/api/spaces", new { kind = "Department", name = "法務部", departmentId = Id(legal) }));
        await Refused(409, "duplicate", admin.PostAsJsonAsync("/api/spaces", new { kind = "Department", name = "法務部二", departmentId = Id(legal) }));

        await using (var db = Db())
        {
            db.AddRange(new Position { PersonId = ids["hr"], DepartmentId = Id(legal), From = new(2020, 1, 1), Kind = PositionKind.Concurrent },
                new Position { PersonId = ids["clerk"], DepartmentId = Id(legal), From = new(2020, 1, 1), Kind = PositionKind.Acting, IsManager = true });
            await db.SaveChangesAsync();
        }
        async Task<string?> Role(string who) => (await Get(await SignedIn(api, who), "/api/spaces")).EnumerateArray()
            .Where(s => Id(s) == Id(space)).Select(s => s.GetProperty("role").GetString()).SingleOrDefault();
        Assert.Equal(("Editor", "Manager", null, null), (await Role("hr"), await Role("clerk"), await Role("member"), await Role("admin")));
    }

    [Fact]
    public async Task Everyone_has_exactly_one_personal_space()
    {
        var clients = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SignedIn(api, "hr")));
        await Task.WhenAll(clients.Select(c => c.GetAsync("/api/spaces")));
        var mine = (await Get(clients[0], "/api/spaces")).EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "Personal");
        Assert.Equal("Manager", mine.GetProperty("role").GetString());
        await Refused(422, "personal_space", clients[0].PostAsJsonAsync($"/api/spaces/{Id(mine)}/grants", new { kind = "Person", principalId = ids["boss"], role = "Viewer" }));
        await Refused(404, "not_found", (await SignedIn(api, "boss")).GetAsync($"/api/spaces/{Id(mine)}/folders"));
    }

    [Fact]
    public async Task Anyone_can_open_a_project_space_and_invite_other_departments()
    {
        var member = await SignedIn(api, "member");
        var project = await Json(await member.PostAsJsonAsync("/api/spaces", new { kind = "Project", name = "ERP 導入" }));
        await Json(await member.PostAsJsonAsync($"/api/spaces/{Id(project)}/grants", new { kind = "Department", principalId = world.Hr.Id, role = "Editor" }));
        Assert.Contains("ERP 導入", Names(await Get(await SignedIn(api, "hr"), "/api/spaces")));
        Assert.DoesNotContain("ERP 導入", Names(await Get(await SignedIn(api, "boss"), "/api/spaces")));
        await Refused(422, "manager_principal", member.PostAsJsonAsync($"/api/spaces/{Id(project)}/grants", new { kind = "Department", principalId = world.Hr.Id, role = "Manager" }));
        await Refused(422, "principal_missing", member.PostAsJsonAsync($"/api/spaces/{Id(project)}/grants", new { kind = "Person", principalId = Guid.NewGuid(), role = "Viewer" }));
    }

    [Fact]
    public async Task The_last_manager_cannot_be_removed_or_downgraded()
    {
        var member = await SignedIn(api, "member");
        var project = Id(await Json(await member.PostAsJsonAsync("/api/spaces", new { kind = "Project", name = "P" })));
        var path = $"/api/spaces/{project}/grants";
        var mine = Id((await Get(member, path))[0]);
        await Refused(409, "last_manager", member.DeleteAsync($"/api/grants/{mine}"));
        await Refused(409, "last_manager", member.PostAsJsonAsync(path, new { kind = "Person", principalId = ids["member"], role = "Editor" }));
        await Refused(409, "last_manager", member.PostAsJsonAsync(path, new { kind = "Person", principalId = ids["member"], role = "Manager", expiresAt = DateTimeOffset.UtcNow.AddDays(1) }));
        // HR has a manager; accounting has nobody in the manager seat, so it does not count.
        await Json(await member.PostAsJsonAsync(path, new { kind = "DepartmentManagers", principalId = world.Accounting.Id, role = "Manager" }));
        await Refused(409, "last_manager", member.DeleteAsync($"/api/grants/{mine}"));
        await Json(await member.PostAsJsonAsync(path, new { kind = "DepartmentManagers", principalId = world.Hr.Id, role = "Manager" }));
        Assert.Equal(HttpStatusCode.NoContent, (await member.DeleteAsync($"/api/grants/{mine}")).StatusCode);
        await Refused(404, "not_found", member.GetAsync(path));
    }

    [Fact]
    public async Task An_administrator_can_appoint_a_manager_but_not_themselves()
    {
        var admin = await SignedIn(api, "admin");
        var path = $"/api/spaces/{world.FinanceSpace.Id}/grants";
        await Refused(403, "self_change", admin.PostAsJsonAsync(path, new { kind = "Person", principalId = ids["admin"], role = "Manager" }));
        await Refused(403, "forbidden", admin.PostAsJsonAsync(path, new { kind = "Department", principalId = world.Hr.Id, role = "Viewer" }));
        await Json(await admin.PostAsJsonAsync(path, new { kind = "Person", principalId = ids["clerk"], role = "Manager" }));
        await Refused(404, "not_found", admin.GetAsync($"/api/spaces/{world.FinanceSpace.Id}/folders"));
        await Refused(403, "forbidden", (await SignedIn(api, "member")).PostAsJsonAsync(path, new { kind = "Person", principalId = ids["hr"], role = "Viewer" }));
        await Refused(404, "not_found", (await SignedIn(api, "hr")).PostAsJsonAsync(path, new { kind = "Person", principalId = ids["hr"], role = "Viewer" }));
    }

    [Fact]
    public async Task Folders_follow_roles_and_cannot_form_a_loop()
    {
        var member = await SignedIn(api, "member");
        var a = await Folder(member, "A");
        var b = await Folder(member, "B", Id(a));
        await Refused(409, "duplicate", member.PostAsJsonAsync("/api/folders", new { spaceId = world.FinanceSpace.Id, name = " a " }));
        await Refused(422, "folder_cycle", Send(member, HttpMethod.Patch, $"/api/folders/{Id(a)}", new { name = "A", parentId = Id(b), restricted = false }, Rev(a)));
        await Refused(403, "forbidden", (await SignedIn(api, "viewer")).PostAsJsonAsync("/api/folders", new { spaceId = world.FinanceSpace.Id, name = "C" }));
        await Refused(404, "not_found", (await SignedIn(api, "hr")).PostAsJsonAsync("/api/folders", new { spaceId = world.FinanceSpace.Id, name = "C" }));
        await Refused(422, "folder_missing", member.PostAsJsonAsync("/api/folders", new { spaceId = world.FinanceSpace.Id, parentId = Guid.NewGuid(), name = "C" }));
    }

    [Fact]
    public async Task Restricting_a_folder_covers_everything_below_it()
    {
        var (member, boss, hr) = (await SignedIn(api, "member"), await SignedIn(api, "boss"), await SignedIn(api, "hr"));
        var path = $"/api/spaces/{world.FinanceSpace.Id}/folders";
        var pay = await Folder(member, "薪資");
        var year = await Folder(member, "2026", Id(pay));
        await Folder(member, "六月", Id(year));
        await Refused(403, "forbidden", Send(member, HttpMethod.Patch, $"/api/folders/{Id(pay)}", new { name = "薪資", restricted = true }, Rev(pay)));
        await Refused(422, "folder_not_restricted", boss.PostAsJsonAsync($"/api/spaces/{world.FinanceSpace.Id}/grants", new { folderId = Id(pay), kind = "Person", principalId = ids["hr"], role = "Viewer" }));
        pay = await Json(await Send(boss, HttpMethod.Patch, $"/api/folders/{Id(pay)}", new { name = "薪資", restricted = true }, Rev(pay)));
        Assert.Equal((0, 3), ((await Get(member, path)).GetArrayLength(), (await Get(boss, path)).GetArrayLength()));

        await Json(await boss.PostAsJsonAsync($"/api/spaces/{world.FinanceSpace.Id}/grants", new { folderId = Id(pay), kind = "Person", principalId = ids["hr"], role = "Editor" }));
        Assert.Equal(3, (await Get(hr, path)).GetArrayLength());
        Assert.Contains("財務部", Names(await Get(hr, "/api/spaces")));

        // Taking the year out of the restricted folder shows it to the whole space, so an editor may not.
        await Json(await boss.PostAsJsonAsync($"/api/spaces/{world.FinanceSpace.Id}/grants", new { folderId = Id(pay), kind = "Person", principalId = ids["clerk"], role = "Editor" }));
        year = (await Get(hr, path)).EnumerateArray().Single(f => f.GetProperty("name").GetString() == "2026");
        await Refused(404, "not_found", Send(hr, HttpMethod.Patch, $"/api/folders/{Id(year)}", new { name = "2026", restricted = false }, Rev(year)));
        await Refused(403, "wider_access", Send(await SignedIn(api, "clerk"), HttpMethod.Patch, $"/api/folders/{Id(year)}", new { name = "2026", restricted = false }, Rev(year)));
        await Json(await Send(boss, HttpMethod.Patch, $"/api/folders/{Id(year)}", new { name = "2026", restricted = false }, Rev(year)));
        Assert.Equal(["2026", "六月"], Names(await Get(member, path)).Order());

        // Opening it again drops its private grants.
        await Json(await Send(boss, HttpMethod.Patch, $"/api/folders/{Id(pay)}", new { name = "薪資", restricted = false }, Rev(pay)));
        Assert.Equal(3, (await Get(member, path)).GetArrayLength());
        await Refused(404, "not_found", hr.GetAsync(path));
    }

    [Fact]
    public async Task Anyone_signed_in_can_look_up_colleagues_to_share_with()
    {
        await Sql("update people set active = false where login = 'boss'");
        var found = await Get(await SignedIn(api, "hr"), "/api/directory?q=測試");
        var names = Names(found.GetProperty("people"));
        Assert.Contains("測試 member", names);
        Assert.DoesNotContain("測試 boss", names);
        Assert.Equal(["財務部"], Names((await Get(await SignedIn(api, "hr"), "/api/directory?q=財務")).GetProperty("departments")));
        Assert.Empty((await Get(await SignedIn(api, "hr"), "/api/directory?q=%25")).GetProperty("people").EnumerateArray());
    }
}
