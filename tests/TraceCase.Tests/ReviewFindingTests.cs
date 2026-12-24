using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;

namespace TraceCase.Tests;

/// <summary>One test for each problem the independent review reproduced.</summary>
public class ReviewFindingTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly byte[] Bytes = "差旅費 1200"u8.ToArray();
    async Task<int> Status(string who, string path) => (int)(await (await As(who)).GetAsync(path)).StatusCode;
    async Task<HttpResponseMessage> Share(string who, Guid document, string principal, string role) =>
        await (await As(who)).PostAsJsonAsync($"/api/documents/{document}/shares", new { kind = "Person", principalId = Ids[principal], role });
    Task Leave(string who) => Sql($"delete from grants where principal_id = '{Ids[who]}' and document_id is null and space_id = '{World.FinanceSpace.Id}'");

    [Fact]
    public async Task What_an_editor_shares_ends_when_the_other_person_leaves_the_space()
    {
        var (mine, _) = await Publish("a.txt", Bytes);
        var (theirs, _) = await Publish("b.txt", Bytes);
        await Refused(403, "self_share", Share("member", mine, "member", "Editor"));
        await Json(await Share("member", mine, "viewer", "Editor"));
        await Json(await Share("boss", theirs, "viewer", "Editor"));
        Assert.Contains("edit", (await Get(await As("viewer"), $"/api/documents/{mine}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        await Leave("viewer");
        // The manager decided to share outside the space. The editor could not.
        Assert.Equal((404, 200), (await Status("viewer", $"/api/documents/{mine}"), await Status("viewer", $"/api/documents/{theirs}")));
        var names = (await Get(await As("viewer"), "/api/documents?scope=Shared")).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString());
        Assert.Equal(["b.txt"], names);
    }

    [Theory]
    [InlineData("會議 紀錄.txt", "會議\u3000紀錄.txt")]
    [InlineData("會議 紀錄.txt", "會議 \u00A0 紀錄.txt")]
    [InlineData("會議.txt", "會議\u3000.txt")]
    [InlineData("會議.txt", "會\u200B議.txt")]
    [InlineData("會議.txt", "\uFEFF會議.txt")]
    public async Task Spaces_and_invisible_characters_do_not_make_a_second_document(string one, string two)
    {
        await Upload(one, Bytes);
        await Refused(409, "name_exists", (await As("member")).PostAsJsonAsync("/api/uploads", new { spaceId = World.FinanceSpace.Id, name = two, size = 3 }));
    }

    [Fact]
    public async Task A_file_missing_from_storage_is_not_reported_as_an_outage()
    {
        var (_, version) = await Upload("a.txt", Bytes);
        await RunInternal();
        var engine = Engine(Main);
        var job = (await Claim(engine, "inspect"))!;
        await Fixture.Objects.Delete(Core.Storage.Zone.Q, (await Version(version)).ObjectKey!);
        var request = new HttpRequestMessage(HttpMethod.Get, job.Input.Url);
        request.Headers.Add("X-Lease", job.Lease.ToString());
        Assert.Equal(410, (int)(await engine.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_download_in_progress_notices_a_raised_level()
    {
        var (document, version) = await Publish("a.txt", Bytes);
        await using var scope = Main.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<DocumentService>();
        await service.DemandDownload(Ids["member"], version, null);
        await Sql($"update documents set level = 4 where id = '{document}'");
        Assert.Equal("approval_required", (await Assert.ThrowsAsync<Core.Fault>(() => service.DemandDownload(Ids["member"], version, null))).Code);
    }

    [Fact]
    public async Task Old_previews_close_when_the_level_rises()
    {
        var (document, version) = await Publish("a.txt", Bytes);
        await Sql($"update versions set preview_pages = 1 where id = '{version}'; update documents set level = 3 where id = '{document}'");
        await Refused(403, "level_raised", (await As("member")).GetAsync($"/api/versions/{version}/pages/1"));
    }

    [Fact]
    public async Task The_history_leaves_out_versions_a_colleague_may_not_see()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        await Upload("a.txt", "v2"u8.ToArray(), documentId: document, baseVersion: 1);
        await RunInternal();
        var engine = Engine(Main);
        while (await Claim(engine, "inspect") is { } job)
            await Done(engine, job, new InspectResult("blocked", Level.L5, new() { ["私密金鑰"] = 1 }, "text", "clean", false, null, "secret"));
        async Task<string> History(string who) => (await Get(await As(who), $"/api/documents/{document}/events")).GetRawText();
        Assert.Contains("\"versionNumber\":2", await History("member"));
        var colleague = await History("clerk");
        Assert.Contains("\"versionNumber\":1", colleague);
        Assert.DoesNotContain("\"versionNumber\":2", colleague);
    }

    [Fact]
    public async Task Two_uploads_of_one_new_name_get_the_answer_that_offers_a_way_out()
    {
        var codes = new List<string?>();
        for (var i = 0; i < 8; i++)
        {
            var ids = new Dictionary<string, Guid>();
            foreach (var who in new[] { "member", "clerk" })
            {
                ids[who] = (await Json(await (await As(who)).PostAsJsonAsync("/api/uploads", new { spaceId = World.FinanceSpace.Id, name = $"r{i}.txt", size = 3 }))).GetProperty("id").GetGuid();
                await (await As(who)).PutAsync($"/api/uploads/{ids[who]}/chunks/1", new ByteArrayContent("abc"u8.ToArray()));
            }
            var both = await Task.WhenAll(ids.Select(async p => await (await As(p.Key)).PostAsJsonAsync($"/api/uploads/{p.Value}/complete", new { })));
            foreach (var refused in both.Where(r => !r.IsSuccessStatusCode))
                codes.Add((await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        Assert.Equal(Enumerable.Repeat("name_exists", 8), codes);
    }

    [Fact]
    public async Task A_review_note_may_have_two_lines()
    {
        var (_, version) = await Upload("a.zip", Bytes);
        await RunInternal();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "inspect"))!, new InspectResult("opaque", Level.L4, [], "", "clean", false, null, null));
        Assert.Equal(HttpStatusCode.NoContent, (await (await As("admin")).PostAsJsonAsync($"/api/versions/{version}/clearance",
            new { approve = true, note = "已確認來源\r\n用途為結案" })).StatusCode);
        Assert.Equal("已確認來源\n用途為結案", (await Version(version)).ReviewNote);
    }

    [Fact]
    public async Task Administrators_see_which_spaces_lost_their_last_manager()
    {
        var admin = await As("admin");
        var made = await Json(await (await As("hr")).PostAsJsonAsync("/api/spaces", new { kind = "Project", name = "專案" }));
        async Task<bool> Managed() => (await Get(admin, "/api/admin/spaces")).EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == made.GetProperty("id").GetGuid()).GetProperty("managed").GetBoolean();
        Assert.True(await Managed());
        await Sql($"update people set active = false where id = '{Ids["hr"]}'");
        Assert.False(await Managed());
    }

    [Fact]
    public async Task A_blocked_first_version_does_not_hold_its_name_for_colleagues()
    {
        var (blocked, _) = await Upload("報表.txt", Bytes, "clerk");
        await RunInternal();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "inspect"))!, Scan(Level.L5, "blocked", reason: "secret"));
        var (document, _) = await Upload("報表.txt", Bytes, "boss");
        Assert.NotEqual(blocked, document);
        // The uploader still finds the blocked one, and why it was blocked.
        Assert.Contains(blocked.ToString(), (await Get(await As("clerk"), "/api/documents?scope=Trash")).GetRawText());
    }

    [Fact]
    public async Task Removing_a_member_uses_the_role_they_hold_now()
    {
        var made = (await Json(await (await As("hr")).PostAsJsonAsync("/api/spaces", new { kind = "Project", name = "專案" }))).GetProperty("id").GetGuid();
        var grant = (await Json(await (await As("hr")).PostAsJsonAsync($"/api/spaces/{made}/grants", new { kind = "Person", principalId = Ids["clerk"], role = "Viewer" }))).GetProperty("id").GetGuid();
        await using var scope = Main.Services.CreateAsyncScope();
        var stale = await scope.ServiceProvider.GetRequiredService<Core.TraceDb>().Grants.SingleAsync(g => g.Id == grant);
        await Sql($"update grants set role = case when id = '{grant}' then 3 else 1 end where space_id = '{made}'");
        var revoke = scope.ServiceProvider.GetRequiredService<Core.Spaces.SpaceService>().Revoke(new(Ids["hr"], default, "", default, false), stale);
        Assert.Equal("last_manager", (await Assert.ThrowsAsync<Core.Fault>(() => revoke)).Code);
    }
}
