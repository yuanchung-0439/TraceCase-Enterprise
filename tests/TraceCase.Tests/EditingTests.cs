using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class EditingTests(Fixture fixture) : ApprovalTest(fixture)
{
    static readonly byte[] First = "第一版"u8.ToArray();
    readonly FakeEditor editor = new();
    readonly Lines log = new();

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Editing:Url", "http://editor.test:9980");
        builder.UseSetting("Editing:PublicUrl", "https://edit.example.test");
        builder.UseSetting("Editing:WopiUrl", "http://core.test:8082");
        builder.UseSetting("PublicUrl", "https://docs.example.test");
        builder.UseSetting("Logging:LogLevel:Default", "Trace");
        builder.ConfigureTestServices(s =>
        {
            s.AddHttpClient<EditorClient>().ConfigurePrimaryHttpMessageHandler(() => editor);
            s.AddLogging(l => l.ClearProviders().AddProvider(log));
        });
    }

    sealed class FakeEditor : HttpMessageHandler
    {
        public bool Down;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) => Down
            ? throw new HttpRequestException("down")
            : Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""
                    <?xml version="1.0"?><wopi-discovery><net-zone name="external-http"><app name="writer">
                    <action default="true" ext="docx" name="edit" urlsrc="http://wrong.test/browser/abc123/cool.html?"/>
                    <action default="true" ext="xlsx" name="edit" urlsrc="http://wrong.test/browser/abc123/cool.html?"/>
                    <action default="true" ext="pptx" name="edit" urlsrc="http://wrong.test/browser/abc123/cool.html?"/>
                    </app></net-zone></wopi-discovery>
                    """),
            });
    }

    sealed record Place(Guid Document, Guid Session, Guid Seat, string Token, string Action, long Ttl);

    async Task<HttpResponseMessage> TryJoin(string who, Guid id) => await (await As(who)).PostAsync($"/api/documents/{id}/edit", null);

    async Task<Place> Join(string who, Guid id)
    {
        var ticket = await Json(await TryJoin(who, id));
        var action = ticket.GetProperty("action").GetString()!;
        var source = Uri.UnescapeDataString(action.Split("WOPISrc=")[1].Split('&')[0]);
        return new(id, Guid.Parse(source[(source.LastIndexOf('/') + 1)..]), ticket.GetProperty("seat").GetGuid(), ticket.GetProperty("token").GetString()!, action, ticket.GetProperty("tokenTtl").GetInt64());
    }

    HttpClient Wopi(string token, string port = "8082")
    {
        var client = Main.CreateClient();
        client.DefaultRequestHeaders.Add("Test-Port", port);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    Task<HttpResponseMessage> Info(Place at, string port = "8082") => Wopi(at.Token, port).GetAsync($"/wopi/files/{at.Session}");
    Task<HttpResponseMessage> Read(Place at) => Wopi(at.Token).GetAsync($"/wopi/files/{at.Session}/contents");
    async Task<string> Text(Place at) => await (await Read(at)).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

    Task<HttpResponseMessage> TrySave(Place at, string text, string? known = null, bool changed = true, bool closing = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/wopi/files/{at.Session}/contents") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };
        request.Headers.Add("X-WOPI-Override", "PUT");
        request.Headers.Add("X-COOL-WOPI-IsModifiedByUser", changed ? "true" : "false");
        if (closing) request.Headers.Add("X-COOL-WOPI-IsExitSave", "true");
        if (known is not null) request.Headers.Add("X-COOL-WOPI-Timestamp", known);
        return Wopi(at.Token).SendAsync(request);
    }

    async Task<string> Save(Place at, string text, string? known = null, bool changed = true, bool closing = false) =>
        (await Json(await TrySave(at, text, known, changed, closing))).GetProperty("LastModifiedTime").GetString()!;

    async Task<HttpResponseMessage> TrySeen(string who, Place at, bool left = false) =>
        await (await As(who)).PostAsJsonAsync($"/api/documents/{at.Document}/editors", new { seat = at.Seat, left });
    async Task<JsonElement> Seen(string who, Place at, bool left = false) => await Json(await TrySeen(who, at, left));
    static string[] Names(JsonElement editors) => [.. editors.EnumerateArray().Select(e => e.GetProperty("name").GetString()!.Replace("測試 ", "")).Order()];

    async Task<Guid> Office(string name = "規章.docx", Level level = Level.L2) => (await Publish(name, First, level)).Document;
    async Task Remove(string who)
    {
        await using var db = Db();
        await db.Positions.Where(p => p.PersonId == Ids[who]).ExecuteDeleteAsync();
    }
    async Task<JsonElement> View(string who, Guid id) => await Get(await As(who), $"/api/documents/{id}");
    async Task<EditSession> Session(Place at)
    {
        await using var db = Db();
        return await db.EditSessions.AsNoTracking().SingleAsync(s => s.Id == at.Session);
    }

    [Fact]
    public async Task Two_people_join_one_session_and_both_saves_stay()
    {
        var id = await Office();
        var (member, boss) = (await Join("member", id), await Join("boss", id));
        Assert.Equal(member.Session, boss.Session);
        Assert.NotEqual(member.Token, boss.Token);
        // The address comes from our settings. The token must never be part of it.
        Assert.StartsWith("https://edit.example.test/browser/abc123/cool.html?WOPISrc=http%3A%2F%2Fcore.test%3A8082%2Fwopi%2Ffiles%2F", member.Action);
        Assert.DoesNotContain(member.Token, member.Action);
        Assert.Equal("第一版", await Text(member));
        var known = await Save(member, "第一版 甲");
        Assert.Equal("第一版 甲", await Text(boss));
        await Save(boss, "第一版 甲 乙", known);
        Assert.Equal("第一版 甲 乙", await Text(member));
        // One working file is kept, not one for every save.
        Assert.Single(await Fixture.Objects.List(Zone.Q, $"edits/{member.Session:n}/"));
        Assert.Equal(["boss", "member"], Names((await Seen("member", member)).GetProperty("editors")));
    }

    [Fact]
    public async Task Two_simultaneous_first_joins_make_one_session()
    {
        var id = await Office();
        await (await As("member")).GetAsync("/api/me");
        await (await As("boss")).GetAsync("/api/me");
        var places = await Task.WhenAll(Join("member", id), Join("boss", id));
        Assert.Equal(places[0].Session, places[1].Session);
    }

    [Theory]
    [InlineData("member", "a.docx", Level.L1, 200, null), InlineData("member", "a.xlsx", Level.L2, 200, null), InlineData("member", "a.pptx", Level.L3, 200, null)]
    [InlineData("viewer", "a.docx", Level.L1, 403, "forbidden"), InlineData("hr", "a.docx", Level.L1, 404, "not_found")]
    [InlineData("member", "a.txt", Level.L1, 422, "offline_only"), InlineData("member", "a.doc", Level.L1, 422, "offline_only")]
    [InlineData("member", "a.docx", Level.L4, 422, "offline_only")]
    public async Task Only_editors_of_L1_to_L3_office_files_can_join(string who, string name, Level level, int status, string? code)
    {
        Guid id;
        await using (var db = Db())
        {
            id = World.File(db, World.FinanceSpace, name, Ids["boss"], level: level).Id;
            await db.SaveChangesAsync();
        }
        if (code is null) await Join(who, id);
        else await Refused(status, code, TryJoin(who, id));
        if (status == 404) return;
        Assert.Equal(code is null, (await View(who, id)).GetProperty("actions").EnumerateArray().Any(a => a.GetString() == "editOnline"));
    }

    [Fact]
    public async Task Very_large_files_are_edited_offline()
    {
        var id = await Office();
        await Sql("update versions set size = 100 * 1024 * 1024 + 1");
        await Refused(422, "offline_only", TryJoin("member", id));
    }

    [Theory]
    [InlineData("version"), InlineData("checkout"), InlineData("name"), InlineData("delete"), InlineData("submit")]
    public async Task Session_blocks_uploads_check_outs_and_submissions(string change)
    {
        var draft = await Draft(Notice);
        await Join("member", draft.Document);
        async Task<HttpResponseMessage> Try(string who)
        {
            var client = await As(who);
            var view = await View(who, draft.Document);
            return change switch
            {
                "version" => await client.PostAsJsonAsync("/api/uploads", new { spaceId = World.FinanceSpace.Id, documentId = draft.Document, baseVersion = 1, name = "新.docx", size = 3 }),
                "checkout" => await client.PostAsync($"/api/documents/{draft.Document}/checkout", null),
                "name" => await Send(client, HttpMethod.Patch, $"/api/documents/{draft.Document}", new
                { name = "新名稱.docx", typeId = Notice.Id, responsibleId = Ids["member"] }, view.GetProperty("revision").GetUInt32()),
                "delete" => await client.DeleteAsync($"/api/documents/{draft.Document}"),
                _ => await TrySubmit(who, draft.Version),
            };
        }
        foreach (var who in new[] { "boss", "member" }) // Also for the one who edits: the work is not a version yet.
        {
            var answer = await Try(who);
            var body = await answer.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((HttpStatusCode.Conflict, "editing"), (answer.StatusCode, body.GetProperty("code").GetString()));
            Assert.Contains("測試 member", body.GetProperty("detail").GetString());
        }
        Assert.Equal(["member"], Names((await View("boss", draft.Document)).GetProperty("editing").GetProperty("editors")));
    }

    [Fact]
    public async Task Viewers_are_not_told_who_edits()
    {
        var id = await Office();
        var at = await Join("member", id);
        Assert.Equal(JsonValueKind.Null, (await View("viewer", id)).GetProperty("editing").ValueKind);
        await Refused(403, "forbidden", (await As("viewer")).GetAsync($"/api/documents/{id}/editors"));
        await Refused(404, "not_found", TrySeen("boss", at)); // Someone else's place.
    }

    [Fact]
    public async Task Checked_out_or_in_review_document_cannot_be_opened()
    {
        var draft = await Draft(Notice);
        await Ok((await As("member")).PostAsync($"/api/documents/{draft.Document}/checkout", null));
        await Refused(409, "checked_out", TryJoin("boss", draft.Document));
        await Refused(409, "checked_out", TryJoin("member", draft.Document));
        await Submit("member", draft.Version);
        await Refused(409, "in_review", TryJoin("member", draft.Document));
    }

    [Fact]
    public async Task Document_with_a_version_under_inspection_cannot_be_opened()
    {
        var id = await Office();
        await Upload("規章.docx", "第二版"u8.ToArray(), documentId: id, baseVersion: 1);
        await Refused(409, "version_pending", TryJoin("member", id));
    }

    [Fact]
    public async Task Token_works_for_one_session_and_one_person_only()
    {
        Clock.Stop();
        var (one, other) = (await Join("member", await Office("一.docx")), await Join("boss", await Office("二.docx")));
        await Refused(401, "edit_token", Info(one with { Token = other.Token }));
        await Refused(401, "edit_token", Info(one with { Token = "x" }));
        await Refused(401, "edit_token", Info(one with { Token = "" }));
        await Refused(401, "edit_token", TrySave(one with { Token = other.Token }, "x"));
        Assert.Equal(Ids["member"].ToString(), (await Json(await Info(one))).GetProperty("UserId").GetString());

        // It runs out by itself, even while its owner stays signed in.
        Assert.Equal(TimeSpan.FromHours(1), DateTimeOffset.FromUnixTimeMilliseconds(one.Ttl) - DateTimeOffset.FromUnixTimeMilliseconds(Clock.GetUtcNow().ToUnixTimeMilliseconds()));
        for (var i = 0; i < 4; i++)
        {
            Clock.Offset += TimeSpan.FromMinutes(15);
            await (await As("member")).GetAsync("/api/me");
        }
        await Refused(401, "edit_token", Info(one));
        var renewed = await Join("member", one.Document);
        Assert.Equal(one.Session, renewed.Session);
        await Ok(Info(renewed));

        await Ok((await As("member")).PostAsync("/api/auth/logout", null));
        await Refused(401, "edit_token", Info(renewed));
        await Refused(401, "edit_token", TrySave(renewed, "x"));
    }

    [Fact]
    public async Task Wopi_is_closed_on_the_public_port()
    {
        var at = await Join("member", await Office());
        await Refused(404, "not_found", Info(at, "8080"));
        await Refused(404, "not_found", Info(at, "8081"));
        await Ok(Info(at));
    }

    [Theory, InlineData("/api/me"), InlineData("/internal/jobs/claim"), InlineData("/")]
    public async Task Public_api_is_closed_on_the_wopi_port(string path) =>
        await Refused(404, "not_found", Wopi("x").GetAsync(path));

    [Fact]
    public async Task Editor_is_told_what_to_switch_off()
    {
        var plain = await Json(await Info(await Join("member", await Office())));
        Assert.Equal(("規章.docx", First.Length, true), (plain.GetProperty("BaseFileName").GetString(), plain.GetProperty("Size").GetInt32(), plain.GetProperty("UserCanWrite").GetBoolean()));
        Assert.Equal("https://docs.example.test", plain.GetProperty("PostMessageOrigin").GetString());
        foreach (var off in new[] { "DisablePrint", "DisableExport", "UserCanNotWriteRelative" }) Assert.True(plain.GetProperty(off).GetBoolean());
        Assert.False(plain.GetProperty("EnableInsertRemoteImage").GetBoolean());
        Assert.False(plain.GetProperty("DisableCopy").GetBoolean());
        var sensitive = await Json(await Info(await Join("member", await Office("敏感.docx", Level.L3))));
        Assert.True(sensitive.GetProperty("DisableCopy").GetBoolean());
        Assert.StartsWith("測試 member", sensitive.GetProperty("WatermarkText").GetString());
    }

    [Fact]
    public async Task Removed_person_cannot_read_again_but_the_others_work_is_kept()
    {
        var id = await Office();
        var (member, boss) = (await Join("member", id), await Join("boss", id));
        await Remove("member");
        await Refused(401, "edit_token", Info(member));
        await Refused(401, "edit_token", Read(member));
        await Refused(404, "not_found", TryJoin("member", id));
        // The editor saves everyone's work with the pass of whoever typed last.
        await Save(member, "兩個人的內容");
        Assert.Equal("兩個人的內容", await Text(boss));
        var seen = await Seen("boss", boss);
        Assert.Equal(["boss"], Names(seen.GetProperty("editors")));
        Assert.Equal(Ids["member"], seen.GetProperty("removed")[0].GetGuid()); // The page of the others sends them away.
        await using var db = Db();
        var kept = await db.AuditEvents.SingleAsync(e => e.Action == "document.edit.save");
        Assert.Equal((Ids["member"], "kept"), (kept.ActorId!.Value, kept.Result));
    }

    [Fact]
    public async Task Nobody_left_with_rights_means_the_save_is_refused()
    {
        var id = await Office();
        var (member, boss) = (await Join("member", id), await Join("boss", id));
        await Seen("boss", boss, left: true);
        await Remove("member");
        await Refused(401, "edit_token", TrySave(member, "被移除後的內容"));
        Assert.Equal("第一版", await Text(boss));
        Assert.Empty(await Fixture.Objects.List(Zone.Q, $"edits/{member.Session:n}/"));
    }

    [Fact]
    public async Task Save_against_a_changed_file_returns_409_and_1010()
    {
        var at = await Join("member", await Office());
        var opened = (await Json(await Info(at))).GetProperty("LastModifiedTime").GetString()!;
        Clock.Offset += TimeSpan.FromSeconds(1);
        var saved = await Save(at, "二", opened);
        Assert.NotEqual(opened, saved);
        var answer = await TrySave(at, "三", opened);
        Assert.Equal((HttpStatusCode.Conflict, 1010), (answer.StatusCode, (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("COOLStatusCode").GetInt32()));
        Assert.Equal("二", await Text(at));
        // The editor repeats a save whose answer got lost. It is the same content, so nothing is wrong.
        Assert.Equal(saved, await Save(at, "二", opened));
        Assert.Single(await Fixture.Objects.List(Zone.Q, $"edits/{at.Session:n}/"));
    }

    [Fact]
    public async Task Failed_storage_write_leaves_the_last_saved_file()
    {
        var at = await Join("member", await Office());
        await Save(at, "二");
        var stopped = new HttpRequestMessage(HttpMethod.Post, $"/wopi/files/{at.Session}/contents") { Content = new StreamContent(new Broken()) };
        await Assert.ThrowsAnyAsync<Exception>(() => Wopi(at.Token).SendAsync(stopped));
        Assert.Equal("二", await Text(at));
        Assert.Single(await Fixture.Objects.List(Zone.Q, $"edits/{at.Session:n}/"));
    }

    sealed class Broken : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) => throw new IOException("line dropped");
        public override Task CopyToAsync(Stream to, int size, CancellationToken stop) => throw new IOException("line dropped");
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Changed_saves_keep_the_sign_in_alive_and_unchanged_ones_do_not(bool changed)
    {
        Clock.Stop();
        var at = await Join("member", await Office());
        Clock.Offset += TimeSpan.FromMinutes(20);
        await Save(at, "二", changed: changed);
        Clock.Offset += TimeSpan.FromMinutes(11);
        var answer = await TrySave(at, "三");
        Assert.Equal(changed ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, answer.StatusCode);
        Assert.Equal(changed ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await (await As("member")).GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Unchanged_save_stores_nothing()
    {
        var at = await Join("member", await Office());
        await Save(at, "重新排版過的相同內容", changed: false);
        Assert.Null((await Session(at)).WorkingKey);
        Assert.Equal("第一版", await Text(at));
    }

    [Fact]
    public async Task Working_file_is_not_listed_previewed_downloaded_or_searched()
    {
        var (id, version) = await Publish("規章.docx", First, Level.L1);
        await Save(await Join("member", id), "尚未檢測的內容");
        foreach (var who in new[] { "member", "boss", "viewer" })
        {
            var view = await View(who, id);
            Assert.Equal((1, 1), (view.GetProperty("versions").GetArrayLength(), view.GetProperty("currentVersion").GetInt32()));
        }
        await using var db = Db();
        Assert.False(await db.Passages.AnyAsync());
        Assert.False(await db.Jobs.AnyAsync(j => j.Kind == Core.Jobs.JobKind.Inspect && j.State == Core.Jobs.JobState.Waiting));
        Assert.Equal(version, (await db.Versions.SingleAsync(v => v.DocumentId == id)).Id);
    }

    [Fact]
    public async Task Joining_says_so_when_the_editor_is_down_and_blocks_nobody()
    {
        var id = await Office();
        editor.Down = true;
        await Refused(503, "editor_down", TryJoin("member", id));
        await Refused(404, "not_found", TryJoin("hr", id));
        await Ok((await As("boss")).PostAsync($"/api/documents/{id}/checkout", null));
    }

    [Fact]
    public async Task Token_is_stored_as_a_hash_and_never_logged_or_audited()
    {
        var at = await Join("member", await Office());
        await Save(at, "二");
        await Ok(Wopi("").GetAsync($"/wopi/files/{at.Session}?access_token={at.Token}")); // How the editor asks.
        await Refused(401, "edit_token", Wopi("").GetAsync($"/wopi/files/{at.Session}?access_token={at.Token}x"));
        Assert.NotEmpty(log.Written);
        Assert.DoesNotContain(log.Written, line => line.Contains(at.Token));
        await using var db = Db();
        var seat = await db.EditSeats.SingleAsync();
        Assert.Equal(32, seat.TokenHash.Length);
        Assert.Equal(43, at.Token.Length); // 32 random bytes.
        Assert.DoesNotContain(at.Token, JsonSerializer.Serialize((await db.AuditEvents.ToListAsync()).Select(e => e.Detail)));
    }
}
