using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Notices;

namespace TraceCase.Tests;

public class HandoverTests(Fixture fixture) : GovernanceTest(fixture)
{
    async Task<JsonElement> Person(string who) =>
        (await Get(await As("admin"), $"/api/admin/people?q={who}")).GetProperty("items").EnumerateArray().Single(p => p.GetProperty("login").GetString() == who);

    async Task Active(string who, bool active)
    {
        var person = await Person(who);
        await Ok(Send(await As("admin"), HttpMethod.Patch, $"/api/admin/people/{Ids[who]}", new { active }, person.GetProperty("revision").GetUInt32()));
    }

    async Task Move(string who, Guid department)
    {
        var person = await Person(who);
        await Ok(Send(await As("admin"), HttpMethod.Put, $"/api/admin/people/{Ids[who]}/positions", new[] { new { departmentId = department, kind = "Primary", from = "2020-01-01" } }, person.GetProperty("revision").GetUInt32()));
    }

    async Task<JsonElement[]> Open(string who) => [.. (await Get(await As(who), "/api/handovers")).EnumerateArray()];
    Task<HttpResponseMessage> TryAssign(string who, Guid handover, string successor) => TryPost(who, $"/api/handovers/{handover}", new { successorId = Ids[successor] });

    async Task<Guid> Responsible(Guid document)
    {
        await using var db = Db();
        return await db.Documents.Where(d => d.Id == document).Select(d => d.ResponsibleId).SingleAsync();
    }

    /// <summary>A document in the personal space of "member", and the space itself.</summary>
    [Fact]
    public async Task Others_see_whose_personal_space_it_is()
    {
        var (document, _) = await Personal();
        var items = (await Get(await As("admin"), "/api/records/documents")).GetProperty("items").EnumerateArray();
        Assert.Equal("測試 member的個人空間", items.Single(d => d.GetProperty("id").GetGuid() == document).GetProperty("spaceName").GetString());
    }

    async Task<(Guid Document, Guid Space)> Personal()
    {
        var spaces = await Get(await As("member"), "/api/spaces");
        var space = spaces.EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "Personal").GetProperty("id").GetGuid();
        await using var db = Db();
        var document = World.File(db, await db.Spaces.SingleAsync(s => s.Id == space), "私人草稿.docx", Ids["member"]);
        await db.SaveChangesAsync();
        return (document.Id, space);
    }

    [Fact]
    public async Task Turning_an_account_off_lists_what_is_left_for_the_manager()
    {
        var (draft, _) = await Personal();
        Assert.Empty(await Open("boss"));
        await Active("member", false);
        var one = Assert.Single(await Open("boss"));
        Assert.Equal(("Left", "測試 member"), (one.GetProperty("kind").GetString(), one.GetProperty("person").GetProperty("name").GetString()));
        Assert.Equal(["私人草稿.docx", "預算.xlsx"], one.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        await using (var db = Db()) Assert.True(await db.Notices.AnyAsync(n => n.PersonId == Ids["boss"] && n.Kind == NoticeKind.HandoverWaiting));
        // Names, never content.
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("boss")).GetAsync($"/api/documents/{draft}")).StatusCode);

        // Back again before anyone acted: nothing to hand over.
        await Active("member", true);
        Assert.Empty(await Open("boss"));
        // Somebody who leaves nothing behind leaves no work either.
        await Active("clerk", false);
        Assert.Empty(await Open("boss"));
    }

    [Fact]
    public async Task The_successor_takes_over_documents_and_the_personal_space()
    {
        var (draft, space) = await Personal();
        await using (var db = Db())
        {
            db.Add(World.Seat((await db.People.SingleAsync(p => p.Login == "hr")).Id, World.Finance));
            var version = await db.Versions.SingleAsync(v => v.DocumentId == World.Budget.Id);
            db.Add(new Core.Discussion.Comment { DocumentId = World.Budget.Id, VersionId = version.Id, AuthorId = Ids["boss"], Body = "請更新", AssigneeId = Ids["member"], At = Clock.GetUtcNow() });
            await db.SaveChangesAsync();
        }
        await Active("member", false);
        var id = Assert.Single(await Open("boss")).GetProperty("id").GetGuid();
        await Ok(TryAssign("boss", id, "hr"));
        Assert.Equal((Ids["hr"], Ids["hr"]), (await Responsible(World.Budget.Id), await Responsible(draft)));
        Assert.Contains("manage", (await Get(await As("hr"), $"/api/documents/{draft}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Contains(space, (await Get(await As("hr"), "/api/spaces")).EnumerateArray().Select(s => s.GetProperty("id").GetGuid()));
        await using (var db = Db())
        {
            Assert.Equal(Ids["hr"], (await db.Comments.SingleAsync()).AssigneeId);
            Assert.True(await db.Notices.AnyAsync(n => n.PersonId == Ids["hr"] && n.Kind == NoticeKind.HandedOver));
        }
        Assert.Empty(await Open("boss"));
        await Refused(404, "not_found", TryAssign("boss", id, "hr"));
    }

    [Fact]
    public async Task Nobody_else_may_assign_and_the_manager_sees_no_content()
    {
        await Active("member", false);
        var id = Assert.Single(await Open("boss")).GetProperty("id").GetGuid();
        foreach (var who in new[] { "clerk", "hrboss", "admin" })
        {
            Assert.Empty(await Open(who));
            await Refused(404, "not_found", TryAssign(who, id, "boss"));
        }
        // The successor must be able to work where the documents are.
        var refused = await TryAssign("boss", id, "hr");
        Assert.Equal((HttpStatusCode)422, refused.StatusCode);
        Assert.Contains("財務部", await refused.Content.ReadAsStringAsync());
        await Refused(422, "bad_successor", TryAssign("boss", id, "member"));
        Assert.Equal(Ids["member"], await Responsible(World.Budget.Id));
    }

    [Fact]
    public async Task Without_a_manager_records_staff_see_it()
    {
        await using (var db = Db()) await db.Documents.Where(d => d.Id == World.Budget.Id).ExecuteUpdateAsync(d => d.SetProperty(x => x.ResponsibleId, Ids["boss"]));
        await Active("boss", false); // The only manager, so nobody is above them.
        var id = Assert.Single(await Open("admin")).GetProperty("id").GetGuid();
        await Ok(TryAssign("admin", id, "member"));
        Assert.Equal(Ids["member"], await Responsible(World.Budget.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("admin")).GetAsync($"/api/documents/{World.Budget.Id}")).StatusCode);
    }

    [Fact]
    public async Task Moving_department_hands_over_only_the_old_places()
    {
        var (draft, _) = await Personal();
        await Move("member", World.Hr.Id);
        var one = Assert.Single(await Open("boss"));
        Assert.Equal("Moved", one.GetProperty("kind").GetString());
        Assert.Equal("預算.xlsx", Assert.Single(one.GetProperty("documents").EnumerateArray()).GetProperty("name").GetString());
        Assert.Empty(await Open("hrboss"));
        await Ok(TryAssign("boss", one.GetProperty("id").GetGuid(), "boss"));
        Assert.Equal((Ids["boss"], Ids["member"]), (await Responsible(World.Budget.Id), await Responsible(draft)));
        // Moving back after another move cancels what nobody handled yet.
        await using (var db = Db()) await db.Documents.Where(d => d.Id == World.Budget.Id).ExecuteUpdateAsync(d => d.SetProperty(x => x.ResponsibleId, Ids["member"]));
        await Move("member", World.Finance.Id);
        await Move("member", World.Hr.Id);
        Assert.Single(await Open("boss"));
        await Move("member", World.Finance.Id);
        Assert.Empty(await Open("boss"));
        // Leaving covers everything, so an open move is no longer separate work.
        await Move("member", World.Hr.Id);
        await Active("member", false);
        Assert.Empty(await Open("boss"));
        Assert.Equal(2, Assert.Single(await Open("hrboss")).GetProperty("documents").GetArrayLength());
    }
}
