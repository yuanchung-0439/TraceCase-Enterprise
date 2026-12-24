using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Tests;

public class LifecycleTests(Fixture fixture) : PipelineTest(fixture)
{
    DocumentType policy = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        policy = await db.DocumentTypes.SingleAsync(t => t.Name == "制度");
    }

    DateOnly Today => DateOnly.FromDateTime(Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).DateTime);

    /// <summary>A controlled document with one available version per given stage.</summary>
    async Task<Document> Controlled(params (Stage Stage, int Days)[] versions)
    {
        await using var db = Db();
        var document = new Document
        { SpaceId = World.FinanceSpace.Id, Name = $"{Guid.NewGuid():n}.docx", ResponsibleId = Ids["boss"], TypeId = policy.Id, Level = Level.L2, CurrentVersion = versions.Length };
        db.Add(document);
        for (var i = 0; i < versions.Length; i++)
            db.Add(new Version
            {
                DocumentId = document.Id, Number = i + 1, Size = 1, Level = Level.L2, Safety = Safety.Available, UploadedById = Ids["boss"], Stage = versions[i].Stage,
                EffectiveOn = versions[i].Stage >= Stage.Approved ? Today.AddDays(versions[i].Days) : null,
            });
        await db.SaveChangesAsync();
        return document;
    }

    async Task<string?> Seen(string who, Guid id)
    {
        var response = await (await As(who)).GetAsync($"/api/documents/{id}");
        var listed = (await Get(await As(who), $"/api/documents?spaceId={World.FinanceSpace.Id}")).GetProperty("items").EnumerateArray().Any(i => i.GetProperty("id").GetGuid() == id);
        Assert.Equal(response.IsSuccessStatusCode, listed);
        if (!response.IsSuccessStatusCode) return null;
        return string.Join(",", (await Json(response)).GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("number").GetInt32()).Order());
    }

    [Fact]
    public void Stage_moves_only_along_the_diagram()
    {
        (Stage, Stage)[] allowed = [(Stage.Draft, Stage.InReview), (Stage.InReview, Stage.Draft), (Stage.InReview, Stage.Approved), (Stage.Approved, Stage.Effective), (Stage.Approved, Stage.Retired), (Stage.Effective, Stage.Retired)];
        foreach (var from in Enum.GetValues<Stage>())
            foreach (var to in Enum.GetValues<Stage>())
            {
                var version = new Version { DocumentId = default, Number = 1, Size = 1, UploadedById = default, Stage = from };
                if (allowed.Contains((from, to))) Lifecycle.Move(version, to);
                else Assert.Equal("bad_stage", Assert.Throws<Fault>(() => Lifecycle.Move(version, to)).Code);
                Assert.Equal(allowed.Contains((from, to)) ? to : from, version.Stage);
            }
    }

    [Fact]
    public async Task Viewers_of_a_controlled_document_read_only_the_effective_version()
    {
        var document = await Controlled((Stage.Retired, -9), (Stage.Effective, -2), (Stage.Draft, 0));
        Assert.Equal("2", await Seen("viewer", document.Id));
        Assert.Equal("1,2,3", await Seen("member", document.Id));
        var view = await Get(await As("viewer"), $"/api/documents/{document.Id}");
        // The page opens this version, so it must be the one the viewer may read.
        Assert.Equal((2, 2), (view.GetProperty("currentVersion").GetInt32(), view.GetProperty("effectiveVersion").GetInt32()));
        Assert.Equal(3, (await Get(await As("member"), $"/api/documents/{document.Id}")).GetProperty("currentVersion").GetInt32());
    }

    [Fact]
    public async Task Without_an_effective_version_viewers_get_404()
    {
        var draft = await Controlled((Stage.Draft, 0));
        var waiting = await Controlled((Stage.Approved, 1));
        foreach (var id in new[] { draft.Id, waiting.Id })
        {
            Assert.Null(await Seen("viewer", id));
            Assert.Equal("1", await Seen("clerk", id));
        }
    }

    [Fact]
    public async Task The_date_counts_even_before_the_timer_has_run()
    {
        var document = await Controlled((Stage.Effective, -5), (Stage.Approved, 1));
        Assert.Equal("1", await Seen("viewer", document.Id));
        var midnight = Today.AddDays(1).ToDateTime(TimeOnly.MinValue);
        Clock.Offset += new DateTimeOffset(midnight, TimeSpan.FromHours(8)) - Clock.GetUtcNow() - TimeSpan.FromSeconds(30);
        SignOutAll();
        Assert.Equal("1", await Seen("viewer", document.Id));
        Clock.Offset += TimeSpan.FromSeconds(31);
        Assert.Equal("2", await Seen("viewer", document.Id));
    }

    [Fact]
    public async Task Plain_documents_behave_as_before() => Assert.Equal("1", await Seen("viewer", World.Budget.Id));

    [Theory]
    [InlineData("upload")]
    [InlineData("rename")]
    [InlineData("move")]
    [InlineData("type")]
    [InlineData("delete")]
    public async Task Changes_during_review_are_refused(string change)
    {
        var document = await Controlled((Stage.InReview, 0));
        var boss = await As("boss");
        var view = await Get(boss, $"/api/documents/{document.Id}");
        var folder = (await Json(await boss.PostAsJsonAsync("/api/folders", new { spaceId = World.FinanceSpace.Id, name = "制度" }))).GetProperty("id").GetGuid();
        Task<HttpResponseMessage> Patch(string? name = null, Guid? folderId = null, Guid? typeId = null, string who = "boss") =>
            Send(boss, HttpMethod.Patch, $"/api/documents/{document.Id}", new { name = name ?? document.Name, folderId, responsibleId = Ids[who], typeId },
                view.GetProperty("revision").GetUInt32());
        await Refused(409, "in_review", change switch
        {
            "upload" => boss.PostAsJsonAsync("/api/uploads", new { spaceId = World.FinanceSpace.Id, documentId = document.Id, baseVersion = 1, name = document.Name, size = 3 }),
            "rename" => Patch(name: "x.docx", typeId: policy.Id),
            "move" => Patch(folderId: folder, typeId: policy.Id),
            "type" => Patch(),
            _ => boss.DeleteAsync($"/api/documents/{document.Id}"),
        });
        // Handing over responsibility must never wait for a case.
        Assert.True((await Patch(typeId: policy.Id, who: "member")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Setting_a_type_needs_edit_rights_and_undoing_a_published_one_needs_a_manager()
    {
        async Task<HttpResponseMessage> Set(string who, Document document, Guid? typeId)
        {
            await using var db = Db();
            var now = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == document.Id);
            return await Send(await As(who), HttpMethod.Patch, $"/api/documents/{document.Id}", new { name = now.Name, folderId = (Guid?)null, responsibleId = now.ResponsibleId, typeId }, now.Revision);
        }
        await Refused(403, "forbidden", Set("viewer", World.Budget, policy.Id));
        await Refused(422, "type_missing", Set("member", World.Budget, Guid.NewGuid()));
        var set = await Json(await Set("member", World.Budget, policy.Id));
        Assert.Equal((policy.Id, "制度"), (set.GetProperty("type").GetProperty("id").GetGuid(), set.GetProperty("type").GetProperty("name").GetString()));
        Assert.True((await Set("member", World.Budget, null)).IsSuccessStatusCode); // Nothing was published yet.
        var published = await Controlled((Stage.Effective, -1), (Stage.Draft, 0));
        await Refused(403, "wider_access", Set("member", published, null));
        Assert.True((await Set("boss", published, null)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Records_staff_manage_types_and_a_retired_type_is_no_longer_offered()
    {
        await Refused(403, "duty_required", (await As("boss")).PostAsJsonAsync("/api/admin/document-types", new { name = "合約", signature = "S2", active = true }));
        var made = await Json(await (await As("admin")).PostAsJsonAsync("/api/admin/document-types", new { name = "合約", signature = "S2", active = true }));
        var id = made.GetProperty("id").GetGuid();
        async Task<List<string>> Names() => [.. (await Get(await As("member"), "/api/document-types")).EnumerateArray().Where(t => t.GetProperty("active").GetBoolean()).Select(t => t.GetProperty("name").GetString()!)];
        Assert.Equal(["內部表單", "公告", "制度", "合約"], (await Names()).Order(StringComparer.Ordinal));
        Assert.True((await Send(await As("admin"), HttpMethod.Patch, $"/api/admin/document-types/{id}", new { name = "合約", signature = "S2", active = false })).IsSuccessStatusCode);
        Assert.DoesNotContain("合約", await Names());
    }
}
