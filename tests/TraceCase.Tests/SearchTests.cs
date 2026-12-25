using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Search;
using TraceCase.Core.Spaces;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Tests;

public class SearchTests(Fixture fixture) : ApprovalTest(fixture)
{
    async Task<Guid> Write(string name, string[] pages, Folder? folder = null, Space? space = null, Level level = Level.L2, string owner = "member", Safety safety = Safety.Available)
    {
        await using var db = Db();
        var document = World.File(db, space ?? World.FinanceSpace, name, Ids[owner], folder, safety, level);
        document.UpdatedAt = Clock.GetUtcNow();
        var version = db.Versions.Local.Single(v => v.DocumentId == document.Id);
        Fill(db, version, pages);
        await db.SaveChangesAsync();
        return document.Id;
    }

    static void Fill(Core.TraceDb db, Version version, params string[] pages)
    {
        version.PreviewPages = pages.Length;
        for (var i = 0; i < pages.Length; i++) db.Add(Passage.Of(version.Id, i + 1, pages[i]));
    }

    async Task<Version> Next(Guid documentId, int number, string text, Level level = Level.L2, Stage? stage = null, DateOnly? effective = null, bool current = true)
    {
        await using var db = Db();
        var version = new Version { DocumentId = documentId, Number = number, Size = 1, Level = level, Safety = Safety.Available, UploadedById = Ids["member"], Sha256 = Digest };
        if (stage is not null) (version.Stage, version.EffectiveOn) = (stage.Value, effective);
        db.Add(version);
        Fill(db, version, text);
        if (current) await db.Documents.Where(d => d.Id == documentId).ExecuteUpdateAsync(d => d.SetProperty(x => x.CurrentVersion, number));
        await db.SaveChangesAsync();
        return version;
    }

    async Task<JsonElement> Search(string who, string q, string more = "") => await Get(await As(who), $"/api/search?q={Uri.EscapeDataString(q)}{more}");
    async Task<string> Found(string who, string q, string more = "") =>
        string.Join(",", (await Search(who, q, more)).GetProperty("items").EnumerateArray().Select(h => h.GetProperty("name").GetString() + (h.GetProperty("page").ValueKind == JsonValueKind.Number ? ":" + h.GetProperty("page").GetInt32() : "")));

    [Fact]
    public async Task Finds_chinese_words_inside_a_sentence_and_names_the_page()
    {
        await Write("辦法.docx", ["第一章 總則", "各單位辦理採購管理時，應先取得三家報價。"]);
        Assert.Equal("辦法.docx:2", await Found("viewer", "採購管理"));
        Assert.Equal("辦法.docx:2", await Found("viewer", "三家報價"));
        Assert.Equal("", await Found("viewer", "管理採購"));
        Assert.Equal("", await Found("viewer", "採購理管"));
        // The two pairs of characters both exist on the page, but never next to each other.
        await Write("另一份.docx", ["保固期限，期限保固"]);
        Assert.Equal("", await Found("viewer", "固期保"));
    }

    [Fact]
    public async Task Line_breaks_and_recognized_spaces_inside_chinese_do_not_matter()
    {
        await Write("掃描.pdf", ["本公司採\r\n購管理辦法 ISO 9001", "付 款 條 件"]);
        Assert.Equal("掃描.pdf:1", await Found("viewer", "採購管理"));
        Assert.Equal("掃描.pdf:2", await Found("viewer", "付款條件"));
        Assert.Equal("掃描.pdf:1", await Found("viewer", "iso 9001"));
    }

    [Fact]
    public async Task Every_word_must_appear_but_not_on_the_same_page()
    {
        await Write("合約.docx", ["保固期限為一年", "違約金以日計算"]);
        await Write("備忘.docx", ["保固期限另議"]);
        Assert.Equal("合約.docx:1", await Found("viewer", "保固 違約金"));
        Assert.Equal("備忘.docx:1", await Found("viewer", "備忘 保固"));
        Assert.Equal("", await Found("viewer", "保固 不存在的詞"));
    }

    [Fact]
    public async Task Full_width_and_upper_case_make_no_difference()
    {
        await Write("規格.docx", ["適用ＩＳＯ９００１與TraceCase 100%_完成"]);
        foreach (var q in new[] { "iso9001", "ＩＳＯ９００１", "TRACECASE", "100%_完成" }) Assert.Equal("規格.docx:1", await Found("viewer", q));
        Assert.Equal("", await Found("viewer", "100__完成"));
    }

    [Fact]
    public async Task Someone_without_access_finds_neither_name_nor_text()
    {
        Folder secret;
        await using (var db = Db())
        {
            secret = new() { SpaceId = World.FinanceSpace.Id, Name = "限制" };
            secret.AccessRootId = secret.Id;
            db.AddRange(secret, World.Grant(World.FinanceSpace, PrincipalKind.Person, Ids["member"], SpaceRole.Editor, secret));
            await db.SaveChangesAsync();
        }
        await Write("獎金表.docx", ["年終獎金分配"], secret);
        var plain = await Write("獎金辦法.docx", ["年終獎金計算"]);
        Assert.Equal("獎金辦法.docx:1", await Found("viewer", "年終獎金"));
        Assert.Equal("獎金辦法.docx:1", await Found("viewer", "獎金"));
        Assert.Equal(2, (await Search("member", "年終獎金")).GetProperty("items").GetArrayLength());
        Assert.Equal("", await Found("hr", "年終獎金"));
        Assert.Equal("", await Found("admin", "獎金"));
        await using (var db = Db())
        {
            var share = World.Grant(World.FinanceSpace, PrincipalKind.Person, Ids["hr"], SpaceRole.Viewer, document: await db.Documents.SingleAsync(d => d.Id == plain));
            share.ExpiresAt = Clock.GetUtcNow().AddHours(1);
            db.Add(share);
            await db.SaveChangesAsync();
        }
        Assert.Equal("獎金辦法.docx:1", await Found("hr", "年終獎金"));
        Clock.Offset += TimeSpan.FromHours(2);
        SignOutAll();
        Assert.Equal("", await Found("hr", "年終獎金"));
    }

    [Fact]
    public async Task Viewers_do_not_find_the_text_of_a_draft()
    {
        var (document, version) = await Draft(Notice);
        await using (var db = Db())
        {
            Fill(db, await db.Versions.SingleAsync(v => v.Id == version), "舊的停車費率");
            await db.SaveChangesAsync();
        }
        Assert.Equal(("", 1), (await Found("viewer", "停車費率"), (await Search("member", "停車費率")).GetProperty("items").GetArrayLength()));
        await Ok(Approve("boss", await Submit("member", version)));
        await Next(document, 2, "新的停車費率調漲");
        Assert.Equal("", await Found("viewer", "調漲"));
        Assert.Single((await Search("viewer", "停車費率")).GetProperty("items").EnumerateArray());
        Assert.Equal(2, (await Search("member", "調漲")).GetProperty("items")[0].GetProperty("version").GetInt32());
        Assert.Empty((await Search("member", "舊的停車")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Shown_version_matches_what_the_page_opens()
    {
        var today = Today;
        List<Guid> documents = [World.Budget.Id];
        await Next(World.Budget.Id, 2, "二");
        foreach (var second in new[] { (Stage.Draft, (DateOnly?)null), (Stage.InReview, null), (Stage.Approved, today.AddDays(5)), (Stage.Approved, today), (Stage.Effective, today) })
        {
            var (document, first) = await Draft(Notice);
            await using (var db = Db()) await db.Versions.Where(v => v.Id == first).ExecuteUpdateAsync(v => v.SetProperty(x => x.Stage, Stage.Effective).SetProperty(x => x.EffectiveOn, today.AddDays(-9)));
            await Next(document, 2, "二", stage: second.Item1, effective: second.Item2);
            documents.Add(document);
        }
        documents.Add((await Draft(Notice)).Document);
        var asked = await Draft(Notice);
        await Submit("member", asked.Version);
        documents.Add(asked.Document);
        // A viewer who sent in the first draft does not get the second one, which is only planned.
        var (own, sent) = await Draft(Notice);
        await using (var db = Db()) await db.Versions.Where(v => v.Id == sent).ExecuteUpdateAsync(v => v.SetProperty(x => x.UploadedById, Ids["viewer"]));
        await Next(own, 2, "二", stage: Stage.Approved, effective: today.AddDays(5));
        documents.Add(own);
        var checks = 0;
        foreach (var who in new[] { "viewer", "member", "boss", "clerk", "hr" })
            foreach (var document in documents)
            {
                await using var scope = Main.Services.CreateAsyncScope();
                var shown = await (await scope.ServiceProvider.GetRequiredService<AccessPolicy>().Shown(Ids[who])).Where(s => s.DocumentId == document).Select(s => s.VersionId).ToListAsync();
                var response = await (await As(who)).GetAsync($"/api/documents/{document}");
                if (!response.IsSuccessStatusCode) { Assert.Empty(shown); continue; }
                var view = await Json(response);
                Assert.Equal(view.GetProperty("versions").EnumerateArray().Where(v => v.GetProperty("number").GetInt32() == view.GetProperty("currentVersion").GetInt32())
                    .Select(v => v.GetProperty("id").GetGuid()), shown);
                checks++;
            }
        Assert.InRange(checks, 18, 60);
    }

    [Fact]
    public async Task Text_hidden_in_the_preview_is_never_found()
    {
        // The words come from the engine through the same door as the pages.
        var (document, version) = await Publish("清冊.txt", "x"u8.ToArray());
        var engine = Engine(Main);
        var job = (await Claim(engine, "preview"))!;
        async Task Part(int number, object page)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, $"/internal/jobs/{job.Id}/parts/{number}") { Content = JsonContent.Create(page) };
            request.Headers.Add("X-Lease", job.Lease.ToString());
            Assert.True((await engine.SendAsync(request)).IsSuccessStatusCode);
        }
        await Part(1, new { mode = "text", text = "王小明 ••••• 出差旅費", rows = (string[][]?)null, image = (string?)null, notice = (string?)null, search = "王小明 ••••• 出差旅費" });
        await Part(2, new { mode = "masked", text = "本頁含受限內容，無法顯示。", rows = (string[][]?)null, image = (string?)null, notice = (string?)null, search = "" });
        await Done(engine, job, new PreviewResult(2, null));
        Assert.Equal("清冊.txt:1", await Found("viewer", "出差旅費"));
        Assert.Equal("", await Found("viewer", "受限內容"));
        Assert.False((await Get(await As("viewer"), $"/api/versions/{version}/pages/1")).TryGetProperty("search", out _));

        // The level went up later. The page of this version is refused, so its words are too.
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.Level, Level.L3));
        await Refused(403, "level_raised", (await As("viewer")).GetAsync($"/api/versions/{version}/pages/1"));
        Assert.Equal("", await Found("viewer", "出差旅費"));
        Assert.Equal("清冊.txt", await Found("viewer", "清冊"));
    }

    [Fact]
    public async Task Deleted_blocked_and_unreleased_versions_are_not_found()
    {
        var deleted = await Write("刪除.docx", ["共同字詞"]);
        await using (var db = Db()) await db.Documents.Where(d => d.Id == deleted).ExecuteUpdateAsync(d => d.SetProperty(x => x.DeletedAt, Clock.GetUtcNow()));
        foreach (var safety in new[] { Safety.Blocked, Safety.Checking, Safety.NeedsReview }) await Write($"{safety}.docx", ["共同字詞"], safety: safety);
        Assert.Equal("", await Found("member", "共同字詞"));
        Assert.Equal("", await Found("member", "Checking"));
        var changed = await Write("改版.docx", ["共同字詞"]);
        await Next(changed, 2, "已經改寫");
        Assert.Equal("", await Found("member", "共同字詞"));
    }

    [Fact]
    public async Task One_character_searches_names_only_and_says_so()
    {
        await Write("表.docx", ["其他"]);
        await Write("其他.docx", ["表格與附件"]);
        var result = await Search("viewer", "表");
        Assert.Equal((true, "表.docx"), (result.GetProperty("namesOnly").GetBoolean(), await Found("viewer", "表")));
        // Beside a longer word it is left out, and the answer says that too.
        result = await Search("viewer", "附件 格");
        Assert.Equal((false, "格", 1), (result.GetProperty("namesOnly").GetBoolean(), result.GetProperty("skipped")[0].GetString(), result.GetProperty("items").GetArrayLength()));
        await Refused(422, "bad_search", (await As("viewer")).GetAsync("/api/search?q=%20"));
        await Refused(422, "bad_search", (await As("viewer")).GetAsync("/api/search?q=" + new string('x', 201)));
        await Refused(422, "bad_cursor", (await As("viewer")).GetAsync("/api/search?q=abc&cursor=x"));
    }

    [Fact]
    public async Task Snippet_is_plain_pieces_not_html()
    {
        await Write("片段.docx", [new string('前', 300) + "<b>請先核准</b>" + new string('後', 300)]);
        var hit = (await Search("viewer", "核准")).GetProperty("items")[0];
        var pieces = hit.GetProperty("snippet").EnumerateArray().Select(p => (Text: p.GetProperty("text").GetString()!, Match: p.GetProperty("match").GetBoolean())).ToList();
        Assert.Equal("核准", Assert.Single(pieces, p => p.Match).Text);
        Assert.Contains("<b>請先", pieces[0].Text);
        Assert.InRange(pieces.Sum(p => p.Text.Length), 40, 200);
    }

    [Fact]
    public async Task An_old_file_is_found_behind_many_newer_ones()
    {
        var old = await Write("最舊.docx", ["唯一的字詞"]);
        await Sql($"""
            insert into documents (id, space_id, name, responsible_id, level, current_version, created_at, updated_at)
              select md5('n' || i)::uuid, '{World.FinanceSpace.Id}', '新 ' || i, '{Ids["member"]}', 2, 1, now(), now() + interval '1 day' from generate_series(1, 700) i;
            insert into versions (id, document_id, number, size, level, safety, stage, preview_pages, uploaded_by_id, created_at)
              select md5('m' || i)::uuid, md5('n' || i)::uuid, 1, 1, 2, 1, 0, 1, '{Ids["member"]}', now() from generate_series(1, 700) i;
            insert into passages (version_id, page, text, terms) select md5('m' || i)::uuid, 1, '唯一', array['唯一'] from generate_series(1, 700) i;
            """);
        Assert.Equal("最舊.docx:1", await Found("member", "唯一的"));
        Assert.Equal(20, (await Search("member", "唯一")).GetProperty("items").GetArrayLength());
        List<string> seen = [];
        for (string? cursor = ""; cursor is not null;)
        {
            var page = await Search("member", "唯一", cursor == "" ? "" : "&cursor=" + cursor);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(h => h.GetProperty("documentId").GetString()!));
            cursor = page.GetProperty("next").GetString();
        }
        Assert.Equal((701, 701, old.ToString()), (seen.Count, seen.Distinct().Count(), seen[^1]));
    }

    [Fact]
    public async Task Filters_order_and_paging()
    {
        for (var i = 0; i < 25; i++) await Write($"附件{i:00}.docx", ["盤點結果"]);
        await Write("盤點結果.pdf", ["目錄"]);
        await Write("人資.docx", ["盤點結果"], space: World.HrSpace, owner: "hr");
        var first = await Search("member", "盤點結果");
        Assert.Equal(("盤點結果.pdf", 20), (first.GetProperty("items")[0].GetProperty("name").GetString(), first.GetProperty("items").GetArrayLength()));
        var second = await Search("member", "盤點結果", "&cursor=" + first.GetProperty("next").GetString());
        Assert.Equal((6, JsonValueKind.Null), (second.GetProperty("items").GetArrayLength(), second.GetProperty("next").ValueKind));
        Assert.Equal("盤點結果.pdf", await Found("member", "盤點結果", "&extension=pdf"));
        Assert.Equal("", await Found("member", "盤點結果", $"&spaceId={World.HrSpace.Id}"));
        Assert.Equal("", await Found("member", "盤點結果", $"&typeId={Notice.Id}"));
        Assert.Equal("", await Found("member", "盤點結果", "&shared=true"));
        Assert.Equal("", await Found("member", "盤點結果", $"&responsibleId={Ids["hr"]}"));
        Assert.Equal("", await Found("member", "盤點結果", $"&to={Today.AddDays(-1):yyyy-MM-dd}"));
        Assert.Equal("盤點結果.pdf", await Found("member", "盤點結果", $"&extension=pdf&from={Today:yyyy-MM-dd}&to={Today:yyyy-MM-dd}"));
        await using (var share = Db())
        {
            var theirs = await share.Documents.SingleAsync(d => d.Name == "人資.docx");
            share.Add(new Grant { SpaceId = theirs.SpaceId, DocumentId = theirs.Id, Kind = PrincipalKind.Person, PrincipalId = Ids["member"], Role = SpaceRole.Viewer });
            await share.SaveChangesAsync();
        }
        Assert.Equal("人資.docx:1", await Found("member", "盤點結果", "&shared=true"));
        await using var db = Db();
        var audit = await db.AuditEvents.Where(e => e.Action == "search.run").ToListAsync();
        Assert.NotEmpty(audit);
        Assert.DoesNotContain(audit, e => e.Detail?.RootElement.GetRawText().Contains("盤點") == true);
    }

    [Fact]
    public async Task Reindex_covers_existing_files_and_can_be_run_twice()
    {
        var old = await Write("舊檔.docx", ["x"]);
        await Write("新檔.docx", [""]);
        await using (var db = Db()) await db.Passages.Where(p => db.Versions.Any(v => v.Id == p.VersionId && v.DocumentId == old)).ExecuteDeleteAsync();
        async Task<int> Reindex()
        {
            await using var scope = Main.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<SearchService>().Reindex();
        }
        Assert.Equal((1, 0), (await Reindex(), await Reindex()));
        await using var check = Db();
        Assert.Equal(old, (await check.Jobs.Include(j => j.Version).SingleAsync(j => j.Kind == JobKind.Preview)).Version.DocumentId);
    }
}
