using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Spaces;

namespace TraceCase.Tests;

public class DocumentTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly byte[] Bytes = "差旅費 1200"u8.ToArray();
    static List<string> Names(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];
    static List<string> Actions(JsonElement doc) => [.. doc.GetProperty("actions").EnumerateArray().Select(i => i.GetString()!)];
    static uint Rev(JsonElement e) => e.GetProperty("revision").GetUInt32();
    static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    async Task<JsonElement> Doc(string who, Guid id) => await Get(await As(who), $"/api/documents/{id}");
    async Task<int> Status(string who, string path) => (int)(await (await As(who)).GetAsync(path)).StatusCode;

    async Task<HttpResponseMessage> Share(string who, Guid document, string principal, string role = "Viewer", DateTimeOffset? expiresAt = null) =>
        await (await As(who)).PostAsJsonAsync($"/api/documents/{document}/shares", new { kind = "Person", principalId = Ids[principal], role, expiresAt });

    async Task Render(string mode = "text", string text = "差旅費 1200")
    {
        var engine = Engine(Main);
        while (await Claim(engine, "preview") is { } job)
        {
            var part = new HttpRequestMessage(HttpMethod.Put, $"/internal/jobs/{job.Id}/parts/1")
            { Content = JsonContent.Create(new { mode, text, rows = (object?)null, image = (string?)null, notice = (string?)null }) };
            part.Headers.Add("X-Lease", job.Lease.ToString());
            Assert.True((await engine.SendAsync(part)).IsSuccessStatusCode);
            await Done(engine, job, new PreviewResult(1, null));
        }
    }

    /// <summary>Walks the route table, so a new endpoint without a check fails here.</summary>
    [Fact]
    public async Task Every_document_route_is_404_for_someone_outside_the_space()
    {
        var (document, version) = await Publish("a.txt", Bytes);
        var routes = Main.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } t && (t.StartsWith("/api/documents/{") || t.StartsWith("/api/versions/{"))).ToList();
        Assert.InRange(routes.Count, 10, 40);
        object Body(string route) => route switch
        {
            _ when route.EndsWith("shares") => new { kind = "Person", principalId = Ids["hr"], role = "Viewer" },
            _ when route.EndsWith("clearance") => new { approve = true, note = "ok" },
            _ when route.EndsWith("comments") => new { versionId = version, body = "x" },
            _ when route.EndsWith("editors") => new { seat = Guid.NewGuid(), left = false },
            _ when route.EndsWith("links") => new { recipient = "x" },
            _ when route.EndsWith("destroy") || route.EndsWith("review") || route.EndsWith("appeal") => new { note = "x" },
            _ when route.EndsWith("retire") => new { reason = "x" },
            _ when route.EndsWith("download") => new { purpose = "x" },
            _ => new { name = "b.txt", folderId = (Guid?)null, responsibleId = Ids["hr"] },
        };
        foreach (var who in new[] { "hrboss", "admin" }) // admin holds every duty, which must not matter.
            foreach (var route in routes)
            {
                var method = route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single();
                var path = route.RoutePattern.RawText!.Replace("{id:guid}", (route.RoutePattern.RawText.StartsWith("/api/versions") ? version : document).ToString()).Replace("{number:int}", "1");
                if (who != "admin" && path.EndsWith("clearance")) continue; // Needs the duty first.
                var request = new HttpRequestMessage(new(method), path);
                if (method is "POST" or "PATCH") request.Content = JsonContent.Create(Body(path));
                request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
                var response = await (await As(who)).SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{who} {method} {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            }
    }

    [Fact]
    public async Task The_uploader_sees_checking_but_colleagues_do_not()
    {
        var path = $"/api/documents?spaceId={World.FinanceSpace.Id}";
        var (document, version) = await Upload("新檔.txt", Bytes);
        Assert.Contains("新檔.txt", Names(await Get(await As("member"), path)));
        Assert.DoesNotContain("新檔.txt", Names(await Get(await As("boss"), path)));
        var mine = await Doc("member", document);
        Assert.Equal("Checking", mine.GetProperty("versions")[0].GetProperty("safety").GetString());
        Assert.DoesNotContain("download", Actions(mine));
        await Refused(409, "not_ready", (await As("member")).GetAsync($"/api/versions/{version}/pages/1"));

        await RunInternal();
        await Done(Engine(Main), (await Claim(Engine(Main), "inspect"))!, Scan());
        await RunInternal();
        Assert.Contains("新檔.txt", Names(await Get(await As("boss"), path)));

        // The same holds for a second version of a document everyone can read.
        await Upload("新檔.txt", "v2"u8.ToArray(), documentId: document, baseVersion: 1);
        Assert.Equal((2, 1), ((await Doc("member", document)).GetProperty("versions").GetArrayLength(), (await Doc("boss", document)).GetProperty("versions").GetArrayLength()));
        Assert.Equal("Checking", (await Get(await As("member"), path)).GetProperty("items").EnumerateArray().Single(i => Id(i) == document).GetProperty("pending").GetString());
        Assert.Equal(JsonValueKind.Null, (await Get(await As("boss"), path)).GetProperty("items").EnumerateArray().Single(i => Id(i) == document).GetProperty("pending").ValueKind);
    }

    [Fact]
    public async Task Actions_follow_the_role()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        Assert.Equal(["read", "download"], Actions(await Doc("viewer", document)));
        Assert.Equal(["read", "download", "edit", "share"], Actions(await Doc("clerk", document)));
        Assert.Equal(["read", "download", "edit", "share", "shareOutside", "manage"], Actions(await Doc("boss", document)));
    }

    [Fact]
    public async Task A_share_survives_a_new_version_and_shows_only_that_document()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        await Json(await Share("boss", document, "hr"));
        await Publish("a.txt", "v2"u8.ToArray(), documentId: document, baseVersion: 1);
        Assert.Equal(2, (await Doc("hr", document)).GetProperty("currentVersion").GetInt32());
        Assert.Equal(["a.txt"], Names(await Get(await As("hr"), "/api/documents?scope=Shared")));
        Assert.Equal(404, await Status("hr", $"/api/documents/{World.Budget.Id}"));
        Assert.Equal(404, await Status("hr", $"/api/spaces/{World.FinanceSpace.Id}/folders"));
        var share = (await Get(await As("member"), $"/api/documents/{document}/shares"))[0];
        Assert.Equal("測試 hr", share.GetProperty("principalName").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await (await As("member")).DeleteAsync($"/api/grants/{Id(share)}")).StatusCode);
        Assert.Equal(404, await Status("hr", $"/api/documents/{document}"));
    }

    [Fact]
    public async Task Editors_share_inside_the_space_and_managers_outside()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        await Refused(403, "share_outside_space", Share("member", document, "hr"));
        await Json(await Share("member", document, "viewer", "Editor"));
        await Refused(403, "forbidden", Share("viewer", World.Budget.Id, "member"));
        await Refused(422, "share_role", Share("boss", document, "hr", "Manager"));
        await Refused(422, "expired", Share("boss", document, "hr", expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1)));
        var (checking, _) = await Upload("b.txt", Bytes, "boss");
        await Refused(409, "not_ready", Share("boss", checking, "hr"));
    }

    [Fact]
    public async Task Departments_count_as_members_only_when_the_space_already_reaches_them()
    {
        await using var db = Db();
        var folder = new Folder { SpaceId = World.FinanceSpace.Id, Name = "薪資", Restricted = true };
        folder.AccessRootId = folder.Id;
        db.AddRange(folder, World.Grant(World.FinanceSpace, Core.Access.PrincipalKind.Person, Ids["member"], Core.Access.SpaceRole.Editor, folder));
        await db.SaveChangesAsync();
        async Task<HttpResponseMessage> To(Guid document, string kind, Core.Directory.Department department) => await (await As("member"))
            .PostAsJsonAsync($"/api/documents/{document}/shares", new { kind, principalId = department.Id, role = "Viewer" });

        var (open, _) = await Publish("a.txt", Bytes);
        await Json(await To(open, "Department", World.Accounting));
        await Json(await To(open, "DepartmentManagers", World.Finance));
        await Refused(403, "share_outside_space", To(open, "Department", World.Hr));
        await Refused(403, "share_outside_space", To(open, "DepartmentManagers", World.Hr));

        // Colleagues in the space are still outsiders to a restricted folder.
        var (secret, _) = await Publish("b.txt", Bytes, folderId: folder.Id);
        await Refused(403, "share_outside_space", To(secret, "Department", World.Finance));
        await Refused(403, "share_outside_space", Share("member", secret, "viewer"));
        await Json(await Share("boss", secret, "viewer"));
        Assert.Equal(200, await Status("viewer", $"/api/documents/{secret}"));
    }

    [Fact]
    public async Task Only_the_responsible_person_resumes_a_suspended_share()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        var share = Id(await Json(await Share("boss", document, "hr")));
        await Publish("a.txt", "v2"u8.ToArray(), Level.L3, documentId: document, baseVersion: 1);
        Assert.Equal(404, await Status("hr", $"/api/documents/{document}"));
        await Refused(409, "share_suspended", Share("boss", document, "hr"));
        await Refused(403, "responsible_only", (await As("boss")).PostAsync($"/api/grants/{share}/resume", null));
        await Refused(404, "not_found", (await As("hr")).PostAsync($"/api/grants/{share}/resume", null));
        Assert.Equal(HttpStatusCode.NoContent, (await (await As("member")).PostAsync($"/api/grants/{share}/resume", null)).StatusCode);
        Assert.Equal(200, await Status("hr", $"/api/documents/{document}"));
    }

    [Fact]
    public async Task Moving_out_of_a_restricted_folder_needs_a_manager()
    {
        await using var db = Db();
        var folder = new Folder { SpaceId = World.FinanceSpace.Id, Name = "薪資", Restricted = true };
        folder.AccessRootId = folder.Id;
        db.Add(folder);
        db.Add(World.Grant(World.FinanceSpace, Core.Access.PrincipalKind.Person, Ids["clerk"], Core.Access.SpaceRole.Editor, folder));
        await db.SaveChangesAsync();
        var (document, _) = await Publish("a.txt", Bytes, who: "clerk", folderId: folder.Id);
        var doc = await Doc("clerk", document);
        object Change(Guid? to, string name = "a.txt", string responsible = "clerk") => new { name, folderId = to, responsibleId = Ids[responsible] };
        var path = $"/api/documents/{document}";
        await Refused(403, "wider_access", Send(await As("clerk"), HttpMethod.Patch, path, Change(null), Rev(doc)));
        doc = await Json(await Send(await As("clerk"), HttpMethod.Patch, path, Change(folder.Id, "b.txt"), Rev(doc)));
        await Refused(422, "type_changed", Send(await As("clerk"), HttpMethod.Patch, path, Change(folder.Id, "b.exe"), Rev(doc)));
        await Refused(422, "responsible_access", Send(await As("clerk"), HttpMethod.Patch, path, Change(folder.Id, "b.txt", "member"), Rev(doc)));
        await Refused(422, "folder_missing", Send(await As("boss"), HttpMethod.Patch, path, Change(Guid.NewGuid(), "b.txt"), Rev(doc)));
        await Json(await Send(await As("boss"), HttpMethod.Patch, path, Change(null, "b.txt", "member"), Rev(doc)));
        await Refused(412, "stale", Send(await As("boss"), HttpMethod.Patch, path, Change(null, "c.txt"), Rev(doc)));
        doc = await Doc("viewer", document);
        Assert.Equal(("b.txt", Ids["member"]), (doc.GetProperty("name").GetString(), doc.GetProperty("responsible").GetProperty("id").GetGuid()));
        await Refused(403, "forbidden", Send(await As("clerk"), HttpMethod.Patch, path, Change(null, "b.txt", "clerk"), Rev(doc)));
        await Refused(409, "name_exists", Send(await As("boss"), HttpMethod.Patch, $"/api/documents/{(await Publish("d.txt", Bytes)).Document}",
            new { name = "B.txt", folderId = (Guid?)null, responsibleId = Ids["member"] }, Rev(await Doc("boss", (await Find("d.txt"))))));
    }

    async Task<Guid> Find(string name)
    {
        await using var db = Db();
        return await db.Documents.Where(d => d.Name == name).Select(d => d.Id).SingleAsync();
    }

    [Fact]
    public async Task A_deleted_document_restores_with_its_versions()
    {
        var (document, _) = await Publish("a.txt", Bytes);
        await Publish("a.txt", "v2"u8.ToArray(), documentId: document, baseVersion: 1);
        var path = $"/api/documents/{document}";
        await Refused(403, "forbidden", (await As("viewer")).DeleteAsync(path));
        Assert.Equal(HttpStatusCode.NoContent, (await (await As("member")).DeleteAsync(path)).StatusCode);
        Assert.Equal(404, await Status("member", path));
        Assert.Equal(["a.txt"], Names(await Get(await As("clerk"), "/api/documents?scope=Trash")));
        Assert.Empty(Names(await Get(await As("viewer"), "/api/documents?scope=Trash")));
        Assert.Empty(Names(await Get(await As("hrboss"), "/api/documents?scope=Trash")));
        await Refused(404, "not_found", (await As("viewer")).PostAsync(path + "/restore", null));

        var (blocking, _) = await Upload("a.txt", Bytes); // The name is free while the first one is deleted.
        await Refused(409, "name_exists", (await As("member")).PostAsync(path + "/restore", null));
        await (await As("member")).DeleteAsync($"/api/documents/{blocking}");
        Assert.Equal(HttpStatusCode.NoContent, (await (await As("member")).PostAsync(path + "/restore", null)).StatusCode);
        Assert.Equal(2, (await Doc("member", document)).GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public async Task Previews_carry_a_watermark_and_are_recorded()
    {
        var (document, version) = await Publish("a.txt", Bytes);
        var pages = $"/api/versions/{version}/pages/";
        Assert.Equal("Rendering", (await Doc("viewer", document)).GetProperty("versions")[0].GetProperty("preview").GetString());
        await Refused(404, "no_page", (await As("viewer")).GetAsync(pages + 1));
        await Render();
        var response = await (await As("viewer")).GetAsync(pages + 1);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var page = await Json(response);
        Assert.Equal(("差旅費 1200", 1), (page.GetProperty("text").GetString(), page.GetProperty("pages").GetInt32()));
        Assert.Contains("測試 viewer", page.GetProperty("watermark").GetString());
        Assert.Contains("v1", page.GetProperty("watermark").GetString());
        await Refused(404, "no_page", (await As("viewer")).GetAsync(pages + 2));
        await using var db = Db();
        Assert.Equal(Ids["viewer"], (await db.AuditEvents.SingleAsync(e => e.Action == "version.view" && e.VersionId == version)).ActorId);
        await Refused(403, "forbidden", (await As("viewer")).GetAsync($"/api/documents/{document}/events"));
        var events = await Get(await As("member"), $"/api/documents/{document}/events");
        Assert.Equal(["version.view", "version.release", "version.inspect", "version.upload"], events.EnumerateArray().Select(e => e.GetProperty("action").GetString()));
        Assert.Equal("測試 viewer", events[0].GetProperty("actorName").GetString());
    }

    [Fact]
    public async Task Paging_has_no_gaps_or_repeats_while_rows_are_added()
    {
        await using var db = Db();
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 0; i < 130; i++)
        {
            var d = World.File(db, World.FinanceSpace, $"批次 {i:000}_%.txt", Ids["member"]);
            d.UpdatedAt = start.AddSeconds(i / 3); // Several rows share a time.
        }
        await db.SaveChangesAsync();
        var client = await As("viewer");
        List<string> seen = [];
        for (string? cursor = null, first = "1"; first is not null || cursor is not null; first = null)
        {
            var page = await Get(client, $"/api/documents?spaceId={World.FinanceSpace.Id}&q={Uri.EscapeDataString("批次")}&cursor={Uri.EscapeDataString(cursor ?? "")}");
            seen.AddRange(Names(page));
            cursor = page.GetProperty("next").GetString();
            World.File(db, World.FinanceSpace, $"批次 新 {seen.Count}.txt", Ids["member"]).UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Equal((130, 130), (seen.Count, seen.Distinct().Count()));
        Assert.Empty(Names(await Get(client, "/api/documents?q=" + Uri.EscapeDataString("批次%新"))));
        Assert.Equal(["批次 007_%.txt"], Names(await Get(client, "/api/documents?q=" + Uri.EscapeDataString("007_%"))));
        await Refused(422, "bad_cursor", client.GetAsync("/api/documents?cursor=xyz"));
    }

    [Fact]
    public async Task Browsing_shows_one_folder_and_searching_shows_all_below()
    {
        await using var db = Db();
        var folder = new Folder { SpaceId = World.FinanceSpace.Id, Name = "2026" };
        db.Add(folder);
        World.File(db, World.FinanceSpace, "六月預算.xlsx", Ids["member"], folder);
        await db.SaveChangesAsync();
        var client = await As("viewer");
        var space = $"/api/documents?spaceId={World.FinanceSpace.Id}";
        Assert.Equal(["預算.xlsx"], Names(await Get(client, space)));
        Assert.Equal(["六月預算.xlsx"], Names(await Get(client, $"{space}&folderId={folder.Id}")));
        Assert.Equal(2, Names(await Get(client, $"{space}&q=預算")).Count);
        Assert.Equal(2, Names(await Get(client, "/api/documents")).Count);
        Assert.Empty(Names(await Get(await As("hr"), $"{space}&q=預算")));
    }

    [Fact]
    public async Task Only_auditors_read_the_whole_log()
    {
        await Publish("a.txt", Bytes);
        await Refused(403, "duty_required", (await As("boss")).GetAsync("/api/audit"));
        var log = await Get(await As("admin"), $"/api/audit?actor={Ids["member"]}");
        Assert.Contains("version.upload", log.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("action").GetString()));
        Assert.All(log.GetProperty("items").EnumerateArray(), e => Assert.Equal("測試 member", e.GetProperty("actorName").GetString()));
        Assert.Empty((await Get(await As("admin"), $"/api/audit?to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"))}")).GetProperty("items").EnumerateArray());
    }
}
