using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class UploadTests(Fixture fixture) : ApiTest(fixture)
{
    const int Chunk = 8 * 1024 * 1024;
    World world = null!;
    WebApplicationFactory<Program> api = null!;
    HttpClient member = null!;
    readonly Dictionary<string, Guid> ids = [];

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        world = await World.Build(db, async (login, duties) => { var p = await Person(login, duties); ids[login] = p.Id; return p; });
        api = Api();
        member = await SignedIn(api, "member");
    }

    object Input(string name, long size, Guid? documentId = null, int? baseVersion = null, string? level = null, Guid? folderId = null) =>
        new { spaceId = world.FinanceSpace.Id, folderId, documentId, baseVersion, name, size, level };

    async Task<Guid> Begin(object input, HttpClient? client = null) =>
        (await Json(await (client ?? member).PostAsJsonAsync("/api/uploads", input))).GetProperty("id").GetGuid();

    static Task<HttpResponseMessage> Put(HttpClient client, Guid id, int n, byte[] bytes) =>
        client.PutAsync($"/api/uploads/{id}/chunks/{n}", new ByteArrayContent(bytes));

    static Task<HttpResponseMessage> Complete(HttpClient client, Guid id, string? sha256 = null) =>
        client.PostAsJsonAsync($"/api/uploads/{id}/complete", new { sha256 });

    async Task<JsonElement> Upload(string name, byte[] bytes, Guid? documentId = null, int? baseVersion = null)
    {
        var id = await Begin(Input(name, bytes.Length, documentId, baseVersion));
        Assert.Equal(HttpStatusCode.NoContent, (await Put(member, id, 1, bytes)).StatusCode);
        return await Json(await Complete(member, id));
    }

    [Fact]
    public async Task An_upload_resumes_on_another_api_after_a_dropped_chunk()
    {
        var bytes = RandomNumberGenerator.GetBytes(Chunk * 2 + 5);
        var other = await SignedIn(Api(), "member");
        var id = await Begin(Input("合約 草稿.docx", bytes.Length));
        await Put(member, id, 1, bytes[..Chunk]);
        await Put(member, id, 3, bytes[(Chunk * 2)..]);
        await Refused(422, "size_mismatch", Complete(member, id));
        var state = await Get(other, $"/api/uploads/{id}");
        Assert.Equal([1, 3], state.GetProperty("received").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal((Chunk, 3), (state.GetProperty("chunkSize").GetInt32(), state.GetProperty("chunks").GetInt32()));
        await Put(other, id, 2, new byte[Chunk]);
        await Put(other, id, 2, bytes[Chunk..(Chunk * 2)]); // A retried chunk replaces the first try.

        var done = await Json(await Complete(other, id));
        Assert.Equal((1, "Checking"), (done.GetProperty("number").GetInt32(), done.GetProperty("safety").GetString()));
        await using var db = Db();
        var version = await db.Versions.Include(v => v.Document).SingleAsync(v => v.Id == done.GetProperty("versionId").GetGuid());
        await using var stored = await Fixture.Objects.Open(Zone.Q, version.ObjectKey!);
        Assert.Equal(SHA256.HashData(bytes), await SHA256.HashDataAsync(stored));
        Assert.Equal((ids["member"], "合約 草稿.docx", (int?)null), (version.Document.ResponsibleId, version.Document.Name, version.Document.CurrentVersion));
        var job = await db.Jobs.SingleAsync();
        Assert.Equal((JobKind.Finalize, version.Id), (job.Kind, job.VersionId));
    }

    [Fact]
    public async Task Completing_twice_returns_the_same_version()
    {
        var id = await Begin(Input("a.txt", 3));
        await Put(member, id, 1, "abc"u8.ToArray());
        var both = await Task.WhenAll(Complete(member, id), Complete(member, id));
        var versions = new[] { await Json(both[0]), await Json(both[1]), await Json(await Complete(member, id)) }.Select(v => v.GetRawText()).Distinct();
        Assert.Single(versions);
        await using var db = Db();
        Assert.Equal((1, 1), (await db.Versions.CountAsync(v => v.Document.Name == "a.txt"), await db.Jobs.CountAsync()));
        await Refused(409, "upload_finished", Put(member, id, 1, "abd"u8.ToArray()));
    }

    [Fact]
    public async Task Sizes_are_checked_before_anything_is_stored()
    {
        await Refused(422, "empty_file", member.PostAsJsonAsync("/api/uploads", Input("a.txt", 0)));
        await Refused(413, "too_large", member.PostAsJsonAsync("/api/uploads", Input("a.txt", 5L * 1024 * 1024 * 1024 + 1)));
        var id = await Begin(Input("a.txt", 3));
        await Refused(422, "size_mismatch", Put(member, id, 1, "abcd"u8.ToArray()));
        await Refused(422, "size_mismatch", Put(member, id, 1, []));
        await Refused(422, "size_mismatch", Put(member, id, 2, "abc"u8.ToArray()));
        await Refused(422, "size_mismatch", Complete(member, id));
        await using var db = Db();
        Assert.False(await db.Documents.AnyAsync(d => d.Name == "a.txt"));
    }

    [Fact]
    public async Task Names_that_look_the_same_are_the_same()
    {
        await Upload("\u3000Re\u0301sume\u0301.TXT ", "abc"u8.ToArray());
        await using var db = Db();
        Assert.True(await db.Documents.AnyAsync(d => d.Name == "Résumé.TXT"));
        var response = await member.PostAsJsonAsync("/api/uploads", Input("résumé.txt", 3));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((409, "name_exists"), ((int)response.StatusCode, body.GetProperty("code").GetString()));
        Assert.True(body.TryGetProperty("documentId", out _));
        // A colleague cannot see an unchecked document, so only learns that the name is taken.
        response = await (await SignedIn(api, "clerk")).PostAsJsonAsync("/api/uploads", Input("résumé.txt", 3));
        body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((409, false), ((int)response.StatusCode, body.TryGetProperty("documentId", out _)));
    }

    [Theory]
    [InlineData("../a.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("..")]
    [InlineData("  ")]
    [InlineData("a\u0000.txt")]
    [InlineData("invoice\u202Efdp.exe")] // Shows as "invoiceexe.pdf".
    public async Task Misleading_names_are_refused(string name) =>
        await Refused(422, "bad_name", member.PostAsJsonAsync("/api/uploads", Input(name, 3)));

    [Fact]
    public async Task Long_names_are_refused()
    {
        await Refused(422, "bad_name", member.PostAsJsonAsync("/api/uploads", Input(new string('檔', 177) + ".txt", 3)));
        await Begin(Input(new string('檔', 176) + ".txt", 3));
    }

    [Fact]
    public async Task A_new_version_needs_the_latest_base_and_a_finished_check()
    {
        var (boss, budget) = (await SignedIn(api, "boss"), world.Budget.Id);
        await Refused(409, "version_conflict", member.PostAsJsonAsync("/api/uploads", Input("預算.xlsx", 3, budget, 0)));
        await Refused(409, "version_conflict", member.PostAsJsonAsync("/api/uploads", Input("預算.xlsx", 3, budget)));
        await Refused(422, "type_changed", member.PostAsJsonAsync("/api/uploads", Input("預算.pdf", 3, budget, 1)));
        await Refused(404, "not_found", (await SignedIn(api, "hr")).PostAsJsonAsync("/api/uploads", Input("預算.xlsx", 3, budget, 1)));

        // Two people start from version 1. The second to finish must not overwrite the first.
        var second = await Begin(Input("我的預算.xlsx", 3, budget, 1), boss);
        await Put(boss, second, 1, "abc"u8.ToArray());
        var done = await Upload("預算 (最終).xlsx", "abc"u8.ToArray(), budget, 1);
        Assert.Equal((2, budget), (done.GetProperty("number").GetInt32(), done.GetProperty("documentId").GetGuid()));
        await Refused(409, "version_pending", Complete(boss, second));
        await Refused(409, "version_pending", member.PostAsJsonAsync("/api/uploads", Input("預算.xlsx", 3, budget, 1)));
        await using var db = Db();
        Assert.Equal("預算.xlsx", (await db.Documents.SingleAsync(d => d.Id == budget)).Name);
        await db.Versions.Where(v => v.Number == 2).ExecuteUpdateAsync(v => v.SetProperty(x => x.Safety, Safety.Available));
        await db.Documents.Where(d => d.Id == budget).ExecuteUpdateAsync(d => d.SetProperty(x => x.CurrentVersion, 2));
        await Refused(409, "version_conflict", Complete(boss, second));
    }

    [Fact]
    public async Task Access_is_checked_at_the_start_and_again_at_the_end()
    {
        await Refused(403, "forbidden", (await SignedIn(api, "viewer")).PostAsJsonAsync("/api/uploads", Input("a.txt", 3)));
        await Refused(404, "not_found", (await SignedIn(api, "hr")).PostAsJsonAsync("/api/uploads", Input("a.txt", 3)));
        await Refused(422, "folder_missing", member.PostAsJsonAsync("/api/uploads", Input("a.txt", 3, folderId: Guid.NewGuid())));
        await Refused(422, "l5_not_available", member.PostAsJsonAsync("/api/uploads", Input("a.txt", 3, level: "L5")));

        var id = await Begin(Input("a.txt", 3));
        await Refused(404, "not_found", (await SignedIn(api, "boss")).GetAsync($"/api/uploads/{id}"));
        await Refused(404, "not_found", Put(await SignedIn(api, "boss"), id, 1, "abc"u8.ToArray()));
        await Put(member, id, 1, "abc"u8.ToArray());
        await Sql($"delete from positions where person_id = '{ids["member"]}'");
        await Refused(404, "not_found", Complete(member, id));
    }

    [Fact]
    public async Task Version_and_job_commit_together_and_the_upload_can_be_retried()
    {
        var id = await Begin(Input("a.txt", 3, level: "L3"));
        await Put(member, id, 1, "abc"u8.ToArray());
        await Sql("alter table jobs add constraint broken check (false)");
        await Refused(500, "unexpected", Complete(member, id));
        await using var db = Db();
        Assert.False(await db.Documents.AnyAsync(d => d.Name == "a.txt"));
        await Sql("alter table jobs drop constraint broken");
        await Json(await Complete(member, id)); // The object was already assembled by the failed try.
        Assert.Equal(Level.L3, (await db.Versions.SingleAsync(v => v.Document.Name == "a.txt")).Chosen);
    }
}
