using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class ClearanceTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly byte[] Bytes = "PK whatever"u8.ToArray();

    async Task<(Guid Document, Guid Version)> Waiting(string who = "member", Level level = Level.L2)
    {
        var ids = await Upload("素材.zip", Bytes, who);
        await RunInternal();
        await Done(Engine(Main), (await Claim(Engine(Main), "inspect"))!, Scan(level, "opaque"));
        return ids;
    }

    async Task<HttpResponseMessage> Clear(string who, Guid version, bool approve = true, string note = "已與上傳者確認來源與用途") =>
        await (await As(who)).PostAsJsonAsync($"/api/versions/{version}/clearance", new { approve, note });

    [Fact]
    public async Task Nobody_clears_their_own_file()
    {
        await Sql("update people set duties = 2 where login = 'member'");
        var (_, version) = await Waiting();
        await Refused(403, "self_review", Clear("member", version));
        await Refused(403, "duty_required", Clear("boss", version));
    }

    [Fact]
    public async Task Clearing_releases_at_L4_and_records_the_note()
    {
        var (document, version) = await Waiting();
        await Refused(422, "bad_text", Clear("admin", version, note: " "));
        Assert.Equal(HttpStatusCode.NoContent, (await Clear("admin", version)).StatusCode);
        await Refused(404, "not_found", Clear("admin", version));
        await RunInternal();
        var v = await Version(version);
        Assert.Equal((Safety.Available, Level.L4, Ids["admin"]), (v.Safety, v.Level, v.ClearedById));
        Assert.Null(await Claim(Engine(Main))); // Nothing safe to render.
        var doc = await Get(await As("boss"), $"/api/documents/{document}");
        Assert.Equal("None", doc.GetProperty("versions")[0].GetProperty("preview").GetString());
        Assert.NotEmpty(doc.GetProperty("versions")[0].GetProperty("previewNotice").GetString()!);
        var log = await Get(await As("boss"), $"/api/documents/{document}/events");
        Assert.Contains(log.EnumerateArray(), e => e.GetProperty("action").GetString() == "version.clear" && e.GetProperty("detail").GetProperty("note").GetString()!.Contains("確認來源"));
    }

    [Fact]
    public async Task Rejecting_removes_the_file_and_tells_the_uploader_why()
    {
        var (document, version) = await Waiting();
        var key = (await Version(version)).ObjectKey!;
        await Clear("admin", version, false, "來源不明");
        var v = (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("versions")[0];
        await Refused(409, "not_ready", (await As("member")).GetAsync($"/api/versions/{version}/pages/1"));
        Assert.Equal(("Blocked", "rejected", "來源不明"), (v.GetProperty("safety").GetString(), v.GetProperty("reason").GetString(), v.GetProperty("reviewNote").GetString()));
        await Assert.ThrowsAsync<ObjectMissing>(() => Fixture.Objects.Open(Zone.Q, key));
    }

    [Fact]
    public async Task Reviewers_see_metadata_but_not_content()
    {
        var (document, version) = await Waiting();
        await Refused(403, "duty_required", (await As("boss")).GetAsync("/api/reviews"));
        await Refused(409, "not_ready", (await As("member")).GetAsync($"/api/versions/{version}/pages/1"));
        var item = Assert.Single((await Get(await As("admin"), "/api/reviews")).EnumerateArray());
        Assert.Equal(("素材.zip", "財務部", "測試 member", "opaque", false), (item.GetProperty("name").GetString(), item.GetProperty("spaceName").GetString(),
            item.GetProperty("uploadedBy").GetString(), item.GetProperty("reason").GetString(), item.GetProperty("mine").GetBoolean()));
        await Refused(404, "not_found", (await As("admin")).GetAsync($"/api/documents/{document}"));
        await Refused(404, "not_found", (await As("admin")).GetAsync($"/api/versions/{version}/pages/1"));
        await Refused(404, "not_found", (await As("admin")).PostAsJsonAsync($"/api/versions/{version}/download", new { purpose = "x" }));
    }

    [Fact]
    public async Task L5_waits_for_two_person_approval()
    {
        var (_, version) = await Waiting(level: Level.L5);
        await Refused(403, "approval_required", Clear("admin", version));
        Assert.Equal(HttpStatusCode.NoContent, (await Clear("admin", version, false)).StatusCode);
    }
}
