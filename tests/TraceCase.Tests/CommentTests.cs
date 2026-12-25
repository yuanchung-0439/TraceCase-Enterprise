using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Access;
using TraceCase.Core.Discussion;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;

namespace TraceCase.Tests;

public class CommentTests(Fixture fixture) : ApprovalTest(fixture)
{
    Guid Budget => World.Budget.Id;
    Guid budgetVersion;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        budgetVersion = await db.Versions.Where(v => v.DocumentId == Budget).Select(v => v.Id).SingleAsync();
    }

    async Task<HttpResponseMessage> TryAdd(string who, string body, Guid? parent = null, string[]? mentions = null, string? assignee = null, DateOnly? due = null, (Guid Document, Guid Version)? on = null)
    {
        var (document, version) = on ?? (Budget, budgetVersion);
        return await (await As(who)).PostAsJsonAsync($"/api/documents/{document}/comments", new
        { versionId = version, body, parentId = parent, mentions = mentions?.Select(m => Ids[m]), assigneeId = assignee is null ? (Guid?)null : Ids[assignee], dueOn = due });
    }

    async Task<Guid> Add(string who, string body, Guid? parent = null, string[]? mentions = null, string? assignee = null, DateOnly? due = null, (Guid Document, Guid Version)? on = null) =>
        (await Json(await TryAdd(who, body, parent, mentions, assignee, due, on))).GetProperty("id").GetGuid();

    async Task<JsonElement> List(string who, Guid? document = null) => await Get(await As(who), $"/api/documents/{document ?? Budget}/comments");
    async Task<string> Bodies(string who, Guid? document = null) => string.Join("|", (await List(who, document)).GetProperty("items").EnumerateArray().Select(c => c.GetProperty("body").GetString()));
    async Task<HttpResponseMessage> TryDone(string who, Guid id, bool done = true) => await (await As(who)).PutAsJsonAsync($"/api/comments/{id}/done", new { done });
    async Task<HttpResponseMessage> TryDelete(string who, Guid id) => await (await As(who)).DeleteAsync($"/api/comments/{id}");
    async Task<HttpResponseMessage> TryEdit(string who, Guid id, object change) => await Send(await As(who), HttpMethod.Patch, $"/api/comments/{id}", change);

    async Task<string> Told(string who)
    {
        await using var db = Db();
        return string.Join(",", await db.Notices.Where(n => n.PersonId == Ids[who]).OrderBy(n => n.Id).Select(n => n.Kind.ToString()).ToListAsync());
    }

    async Task<string> Tasks(string who, string list = "mine") =>
        string.Join("|", (await Get(await As(who), "/api/tasks")).GetProperty(list).EnumerateArray().Select(t => t.GetProperty("body").GetString()));

    async Task Remind()
    {
        await using var scope = Main.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CommentService>().Remind();
    }

    [Fact]
    public async Task Viewers_can_comment_but_someone_deciding_only_cannot()
    {
        await Add("viewer", "第 3 頁的金額請確認");
        Assert.Equal("第 3 頁的金額請確認", await Bodies("member"));
        Assert.True((await List("viewer")).GetProperty("canComment").GetBoolean());

        await Route(Notice, Step("外部", "Person", personId: Ids["hr"]));
        var draft = await Draft(Notice);
        await Submit("member", draft.Version);
        await Add("member", "內部討論", on: draft);
        await Refused(403, "signers_only_read", TryAdd("hr", "可以嗎", on: draft));
        var seen = await List("hr", draft.Document);
        Assert.Equal((false, 0), (seen.GetProperty("canComment").GetBoolean(), seen.GetProperty("items").GetArrayLength()));
        await Refused(404, "not_found", TryAdd("hr", "看不到的文件"));
    }

    [Fact]
    public async Task People_without_access_cannot_be_mentioned_or_assigned()
    {
        await Refused(422, "cannot_read", TryAdd("member", "@人資", mentions: ["boss", "hr"]));
        await Refused(422, "cannot_read", TryAdd("member", "請人資處理", assignee: "hr"));
        await using (var db = Db()) Assert.False(await db.Comments.AnyAsync() || await db.Notices.AnyAsync());
        await Add("member", "@主管 @檢視者", mentions: ["boss", "viewer", "member"]);
        Assert.Equal(("Mentioned", "Mentioned", ""), (await Told("boss"), await Told("viewer"), await Told("member")));

        // Viewers cannot open a draft, so nobody can point them to one.
        var draft = await Draft(Notice);
        await Refused(422, "cannot_read", TryAdd("member", "@檢視者 草稿", mentions: ["viewer"], on: draft));
    }

    [Fact]
    public async Task Viewers_never_see_comments_about_a_draft()
    {
        var one = await Draft(Notice);
        await Add("member", "第一版的草稿討論", on: one);
        await Refused(404, "not_found", (await As("viewer")).GetAsync($"/api/documents/{one.Document}/comments"));
        await Ok(Approve("boss", await Submit("member", one.Version)));
        // The version is in force now, and so is what was said about it.
        Assert.Equal("第一版的草稿討論", await Bodies("viewer", one.Document));

        Guid two;
        await using (var db = Db())
        {
            var next = new Core.Documents.Version { DocumentId = one.Document, Number = 2, Size = 1, Level = Level.L2, Safety = Safety.Available, UploadedById = Ids["member"], Sha256 = Digest };
            db.Add(next);
            await db.Documents.Where(d => d.Id == one.Document).ExecuteUpdateAsync(d => d.SetProperty(x => x.CurrentVersion, 2));
            await db.SaveChangesAsync();
            two = next.Id;
        }
        await Add("member", "第二版改了價格", on: (one.Document, two));
        Assert.Equal("第一版的草稿討論", await Bodies("viewer", one.Document));
        Assert.Equal("第一版的草稿討論|第二版改了價格", await Bodies("boss", one.Document));
        await Refused(404, "not_found", TryAdd("viewer", "猜到編號", on: (one.Document, two)));
    }

    [Fact]
    public async Task Comments_on_plain_documents_stay_after_a_new_version()
    {
        var (document, version) = await Publish("報價單.txt", "一"u8.ToArray());
        var thread = await Add("viewer", "單價是否含稅", on: (document, version));
        await Publish("報價單.txt", "二"u8.ToArray(), documentId: document, baseVersion: 1);
        var item = (await List("viewer", document)).GetProperty("items")[0];
        Assert.Equal(("單價是否含稅", 1), (item.GetProperty("body").GetString(), item.GetProperty("version").GetInt32()));
        // Viewers no longer open version 1, but the conversation goes on.
        await Add("viewer", "補充說明", parent: thread, on: (document, version));
    }

    [Fact]
    public async Task Replies_stay_one_level_deep_and_reach_the_first_author()
    {
        var thread = await Add("viewer", "請確認");
        var reply = await Add("member", "已確認", parent: thread);
        Assert.Equal(("Replied", ""), (await Told("viewer"), await Told("member")));
        await Refused(422, "bad_reply", TryAdd("viewer", "再回覆", parent: reply));
        await Refused(422, "bad_reply", TryAdd("viewer", "不存在", parent: Guid.NewGuid()));
        await Refused(422, "bad_task", TryAdd("viewer", "回覆不能交辦", parent: thread, assignee: "member"));
        Assert.Equal("已確認", (await List("viewer")).GetProperty("items")[0].GetProperty("replies")[0].GetProperty("body").GetString());
    }

    [Fact]
    public async Task Assignee_author_and_managers_can_finish_a_task_and_others_cannot()
    {
        await using (var db = Db())
        {
            db.Add(World.Grant(World.FinanceSpace, PrincipalKind.Person, Ids["clerk"], SpaceRole.Editor));
            await db.SaveChangesAsync();
        }
        await Refused(422, "bad_task", TryAdd("member", "沒有對象", due: Today));
        await Refused(422, "bad_task", TryAdd("member", "已經過去", assignee: "viewer", due: Today.AddDays(-1)));
        var id = await Add("member", "補上附件", assignee: "viewer", due: Today.AddDays(3));
        Assert.Equal(("Assigned", "補上附件", "補上附件"), (await Told("viewer"), await Tasks("viewer"), await Tasks("member", "given")));
        await Refused(403, "forbidden", TryDone("clerk", id));
        await Ok(TryDone("viewer", id));
        await Ok(TryDone("viewer", id));
        Assert.Equal(("TaskDone", ""), (await Told("member"), await Tasks("viewer")));
        await Ok(TryDone("member", id, false));
        await Ok(TryDone("boss", id));
        await Refused(422, "bad_task", TryDone("member", await Add("member", "只是留言")));
    }

    [Fact]
    public async Task Only_the_author_edits_and_the_author_or_a_manager_deletes()
    {
        var id = await Add("viewer", "原文");
        await Refused(403, "forbidden", TryEdit("boss", id, new { body = "主管改的" }));
        await Ok(TryEdit("viewer", id, new { body = "更正", assigneeId = Ids["member"], dueOn = Today }));
        var item = (await List("viewer")).GetProperty("items")[0];
        Assert.Equal(("更正", true), (item.GetProperty("body").GetString(), item.GetProperty("editedAt").ValueKind == JsonValueKind.String));
        Assert.Equal("Assigned", await Told("member"));
        await Ok(TryEdit("viewer", id, new { body = "再更正", assigneeId = Ids["member"], dueOn = Today }));
        Assert.Equal("Assigned", await Told("member")); // Told once.
        await Refused(403, "forbidden", TryDelete("member", id));
        await Ok(TryDelete("boss", id));
        await Refused(404, "not_found", TryDelete("viewer", id));
        await Refused(404, "not_found", TryEdit("hr", id, new { body = "x" }));
    }

    [Fact]
    public async Task Deleted_comment_with_replies_keeps_its_place_without_its_text()
    {
        var kept = await Add("member", "寫錯的內容", mentions: ["boss"]);
        await Add("viewer", "收到", parent: kept);
        var gone = await Add("member", "沒有回覆");
        await Ok(TryDelete("member", kept));
        await Ok(TryDelete("member", gone));
        var item = Assert.Single((await List("boss")).GetProperty("items").EnumerateArray());
        Assert.Equal((true, "", 0, 1), (item.GetProperty("deleted").GetBoolean(), item.GetProperty("body").GetString(), item.GetProperty("mentions").GetArrayLength(), item.GetProperty("replies").GetArrayLength()));
        await using var db = Db();
        Assert.DoesNotContain(await db.Comments.Select(c => c.Body).ToListAsync(), b => b.Contains("寫錯"));
    }

    [Fact]
    public async Task Tasks_of_a_document_i_can_no_longer_read_disappear_from_my_list()
    {
        var id = await Add("member", "請檢視", assignee: "viewer", due: Today);
        await using (var db = Db()) await db.Grants.Where(g => g.PrincipalId == Ids["viewer"]).ExecuteDeleteAsync();
        Assert.Equal("", await Tasks("viewer"));
        await Refused(404, "not_found", TryDone("viewer", id));
        await Remind();
        Assert.Equal("Assigned", await Told("viewer"));
    }

    [Fact]
    public async Task Due_task_reminds_once()
    {
        Clock.Stop();
        await Add("member", "週報", assignee: "viewer", due: Today.AddDays(1));
        await Remind();
        Assert.Equal("Assigned", await Told("viewer"));
        Clock.Offset += TimeSpan.FromDays(2);
        await Task.WhenAll(Remind(), Remind());
        await Remind();
        Assert.Equal("Assigned,TaskDue", await Told("viewer"));
    }

    [Fact]
    public async Task Audit_never_contains_the_comment()
    {
        var id = await Add("member", "機密的留言內容", assignee: "viewer");
        await Ok(TryEdit("member", id, new { body = "機密的更正內容" }));
        await Ok(TryDelete("member", id));
        await using var db = Db();
        var events = await db.AuditEvents.Where(e => e.Action.StartsWith("comment.")).OrderBy(e => e.Id).ToListAsync();
        Assert.Equal(["comment.add", "comment.edit", "comment.delete"], events.Select(e => e.Action));
        Assert.DoesNotContain(events, e => e.Detail?.RootElement.GetRawText().Contains("機密") == true);
    }
}
