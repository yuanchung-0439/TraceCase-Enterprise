using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Notices;

namespace TraceCase.Tests;

public class CheckOutTests(Fixture fixture) : ApprovalTest(fixture)
{
    Guid Budget => World.Budget.Id;

    async Task<HttpResponseMessage> TryTake(string who, Guid? id = null) => await (await As(who)).PostAsync($"/api/documents/{id ?? Budget}/checkout", null);
    async Task<HttpResponseMessage> TryRelease(string who, Guid? id = null) => await (await As(who)).DeleteAsync($"/api/documents/{id ?? Budget}/checkout");
    Task Take(string who, Guid? id = null) => Ok(TryTake(who, id));
    async Task<JsonElement> View(string who, Guid? id = null) => await Get(await As(who), $"/api/documents/{id ?? Budget}");
    async Task<JsonElement> Shown(string who, Guid? id = null) => (await View(who, id)).GetProperty("checkOut");

    async Task<HttpResponseMessage> Change(string who, Guid id, string? name = null, Guid? typeId = null, Guid? folderId = null)
    {
        var view = await View(who, id);
        return await Send(await As(who), HttpMethod.Patch, $"/api/documents/{id}", new
        {
            name = name ?? view.GetProperty("name").GetString(), typeId, folderId, responsibleId = view.GetProperty("responsible").GetProperty("id").GetGuid(),
        }, view.GetProperty("revision").GetUInt32());
    }

    [Fact]
    public async Task Only_one_of_two_simultaneous_check_outs_wins()
    {
        await (await As("member")).GetAsync("/api/auth/me");
        await (await As("boss")).GetAsync("/api/auth/me");
        var answers = await Task.WhenAll(TryTake("member"), TryTake("boss"));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        var refusal = await answers.Single(a => a.StatusCode == HttpStatusCode.Conflict).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("checked_out", refusal.GetProperty("code").GetString());
        // The refused person learns whom to ask.
        Assert.Contains("測試 ", refusal.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("version"), InlineData("name"), InlineData("folder"), InlineData("type"), InlineData("delete"), InlineData("submit")]
    public async Task Others_cannot_change_a_checked_out_document(string change)
    {
        var draft = await Draft(Notice);
        Guid folder;
        await using (var db = Db())
        {
            var made = new Core.Spaces.Folder { SpaceId = World.FinanceSpace.Id, Name = "年度" };
            db.Add(made);
            await db.SaveChangesAsync();
            folder = made.Id;
        }
        await Take("member", draft.Document);
        async Task<HttpResponseMessage> Try(string who) => change switch
        {
            "version" => await (await As(who)).PostAsJsonAsync("/api/uploads", new
            { spaceId = World.FinanceSpace.Id, documentId = draft.Document, baseVersion = 1, name = "新版.docx", size = 3 }),
            "name" => await Change(who, draft.Document, name: $"改名 {who}.docx", typeId: Notice.Id),
            "folder" => await Change(who, draft.Document, folderId: folder, typeId: Notice.Id),
            "type" => await Change(who, draft.Document, typeId: Policy.Id),
            "delete" => await (await As(who)).DeleteAsync($"/api/documents/{draft.Document}"),
            _ => await TrySubmit(who, draft.Version),
        };
        await Refused(409, "checked_out", Try("boss"));
        await Ok(Try("member"));
    }

    [Fact]
    public async Task Holder_uploads_a_version_and_the_check_out_ends()
    {
        var (document, _) = await Publish("報價單.txt", "一"u8.ToArray());
        await Take("member", document);
        Assert.True((await Shown("member", document)).GetProperty("mine").GetBoolean());
        await Upload("報價單.txt", "二"u8.ToArray(), documentId: document, baseVersion: 1);
        Assert.Equal(JsonValueKind.Null, (await Shown("member", document)).ValueKind);
        await using (var db = Db()) await db.Versions.Where(v => v.DocumentId == document).ExecuteUpdateAsync(v => v.SetProperty(x => x.Safety, Core.Documents.Safety.Available));
        await Take("boss", document);
    }

    [Fact]
    public async Task Upload_finished_after_the_check_out_moved_to_someone_else_is_refused()
    {
        var (document, _) = await Publish("報價單.txt", "一"u8.ToArray());
        await Take("member", document);
        var member = await As("member");
        var id = (await Json(await member.PostAsJsonAsync("/api/uploads", new
        { spaceId = World.FinanceSpace.Id, documentId = document, baseVersion = 1, name = "報價單.txt", size = 3 }))).GetProperty("id").GetGuid();
        await member.PutAsync($"/api/uploads/{id}/chunks/1", new ByteArrayContent("二"u8.ToArray()));
        await Ok(TryRelease("boss", document));
        await Take("boss", document);
        await Refused(409, "checked_out", member.PostAsJsonAsync($"/api/uploads/{id}/complete", new { }));
    }

    [Fact]
    public async Task Check_out_ends_after_8_hours_without_a_timer()
    {
        Clock.Stop();
        await Take("member");
        Clock.Offset += new TimeSpan(7, 59, 0);
        SignOutAll();
        await Refused(409, "checked_out", TryTake("boss"));
        Clock.Offset += TimeSpan.FromMinutes(1);
        Assert.Equal(JsonValueKind.Null, (await Shown("boss")).ValueKind);
        await Take("boss");
        Assert.Equal("測試 boss", (await Shown("boss")).GetProperty("person").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Taking_it_again_starts_the_8_hours_anew()
    {
        Clock.Stop();
        await Take("member");
        var first = (await Shown("member")).GetProperty("until").GetDateTimeOffset();
        Clock.Offset += TimeSpan.FromMinutes(20);
        await Take("member");
        Assert.Equal(TimeSpan.FromMinutes(20), (await Shown("member")).GetProperty("until").GetDateTimeOffset() - first);
    }

    [Fact]
    public async Task Manager_can_release_it_and_the_holder_is_told()
    {
        await Take("member");
        await Ok(TryRelease("boss"));
        Assert.Equal(JsonValueKind.Null, (await Shown("member")).ValueKind);
        await using var db = Db();
        var notice = await db.Notices.SingleAsync();
        Assert.Equal((Ids["member"], NoticeKind.CheckOutEnded, (Guid?)Budget), (notice.PersonId, notice.Kind, notice.DocumentId));
        Assert.Equal(["document.checkout", "document.checkin"], await db.AuditEvents.Where(e => e.Action.StartsWith("document.check")).OrderBy(e => e.Id).Select(e => e.Action).ToListAsync());
    }

    [Fact]
    public async Task Returning_ones_own_tells_nobody()
    {
        await Take("member");
        await Ok(TryRelease("member"));
        await Ok(TryRelease("member")); // Twice is fine.
        await using var db = Db();
        Assert.False(await db.Notices.AnyAsync());
    }

    [Fact]
    public async Task Editors_cannot_release_someone_elses()
    {
        await Take("boss");
        await Refused(403, "forbidden", TryRelease("member"));
        Assert.False((await Shown("member")).GetProperty("mine").GetBoolean());
    }

    [Fact]
    public async Task Viewers_cannot_check_out_and_do_not_see_who_has()
    {
        await Refused(403, "forbidden", TryTake("viewer"));
        await Refused(404, "not_found", TryTake("hr"));
        await Take("member");
        Assert.Equal(JsonValueKind.Null, (await Shown("viewer")).ValueKind);
    }

    [Fact]
    public async Task Losing_edit_rights_frees_the_document()
    {
        await Take("member");
        await using (var db = Db()) await db.Positions.Where(p => p.PersonId == Ids["member"]).ExecuteDeleteAsync();
        await Take("boss");
    }

    [Fact]
    public async Task Reading_and_downloading_go_on_as_before()
    {
        var (document, version) = await Publish("報價單.txt", "一"u8.ToArray(), Core.Documents.Level.L1);
        await Take("member", document);
        await Ok((await As("viewer")).PostAsJsonAsync($"/api/versions/{version}/download", new { }));
        Assert.Equal(1, (await View("viewer", document)).GetProperty("currentVersion").GetInt32());
    }

    [Theory, InlineData(Core.Documents.Safety.Checking), InlineData(Core.Documents.Safety.NeedsReview)]
    public async Task Document_with_a_version_under_inspection_cannot_be_checked_out(Core.Documents.Safety safety)
    {
        // Starting from the version before it would later replace that work.
        var (document, _) = await Publish("報價單.txt", "一"u8.ToArray());
        Assert.False((await View("boss", document)).GetProperty("pending").GetBoolean());
        await Upload("報價單.txt", "二"u8.ToArray(), documentId: document, baseVersion: 1);
        await using (var db = Db())
            await db.Versions.Where(v => v.DocumentId == document && v.Number == 2).ExecuteUpdateAsync(v => v.SetProperty(x => x.Safety, safety));
        await Refused(409, "version_pending", TryTake("boss", document));
        // An editor cannot see that version yet, but learns why nothing can be changed. A viewer need not know.
        Assert.True((await View("boss", document)).GetProperty("pending").GetBoolean());
        Assert.False((await View("viewer", document)).GetProperty("pending").GetBoolean());
    }

    [Fact]
    public async Task Document_in_review_cannot_be_checked_out()
    {
        var draft = await Draft(Notice);
        await Take("member", draft.Document);
        await Submit("member", draft.Version);
        Assert.Equal(JsonValueKind.Null, (await Shown("member", draft.Document)).ValueKind); // Submitting ends the work on it.
        await Refused(409, "in_review", TryTake("member", draft.Document));
    }
}
