using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;

namespace TraceCase.Tests;

/// <summary>A world with one API, plus a stand-in for the Python engine.</summary>
public abstract class PipelineTest(Fixture fixture) : ApiTest(fixture)
{
    protected World World = null!;
    protected WebApplicationFactory<Program> Main = null!;
    protected readonly Dictionary<string, Guid> Ids = [];
    readonly Dictionary<string, HttpClient> clients = [];

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        World = await World.Build(db, async (login, duties) => { var p = await Person(login, duties); Ids[login] = p.Id; return p; });
        Main = Api();
    }

    protected async Task<HttpClient> As(string login) =>
        clients.TryGetValue(login, out var client) ? client : clients[login] = await SignedIn(Main, login);

    /// <summary>Needed after moving the clock past the session limit.</summary>
    protected void SignOutAll() => clients.Clear();

    protected static HttpClient Engine(WebApplicationFactory<Program> api, string token = EngineToken, string port = "8081")
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        client.DefaultRequestHeaders.Add("Test-Port", port);
        return client;
    }

    protected async Task<(Guid Document, Guid Version)> Upload(string name, byte[] bytes, string who = "member", string? level = null,
        Guid? documentId = null, int? baseVersion = null, string? sha256 = null, Guid? folderId = null)
    {
        var client = await As(who);
        var id = (await Json(await client.PostAsJsonAsync("/api/uploads",
            new { spaceId = World.FinanceSpace.Id, folderId, documentId, baseVersion, name, size = bytes.Length, level }))).GetProperty("id").GetGuid();
        for (var n = 0; n * UploadService.ChunkSize < bytes.Length; n++)
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/uploads/{id}/chunks/{n + 1}",
                new ByteArrayContent(bytes, n * UploadService.ChunkSize, Math.Min(UploadService.ChunkSize, bytes.Length - n * UploadService.ChunkSize)))).StatusCode);
        var done = await Json(await client.PostAsJsonAsync($"/api/uploads/{id}/complete", new { sha256 }));
        return (done.GetProperty("documentId").GetGuid(), done.GetProperty("versionId").GetGuid());
    }

    /// <summary>Runs every C# step that is ready now.</summary>
    protected async Task RunInternal(int limit = 20)
    {
        for (var i = 0; i < limit; i++)
        {
            await using var scope = Main.Services.CreateAsyncScope();
            if (!await scope.ServiceProvider.GetRequiredService<JobRunner>().RunOne(CancellationToken.None)) return;
        }
    }

    protected static async Task<JobTicket?> Claim(HttpClient engine, params string[] kinds)
    {
        var response = await engine.PostAsJsonAsync("/internal/jobs/claim", new { kinds = kinds.Length == 0 ? ["inspect", "preview"] : kinds, wait = 0 });
        return response.StatusCode == HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<JobTicket>(Contract.Json);
    }

    protected static Task<HttpResponseMessage> Report(HttpClient engine, JobTicket job, string verb, object? body = null, Guid? lease = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/internal/jobs/{job.Id}/{verb}")
        { Content = new StringContent(JsonSerializer.Serialize(body ?? new { }, Contract.Json), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Lease", (lease ?? job.Lease).ToString());
        return engine.SendAsync(request);
    }

    protected static InspectResult Scan(Level level = Level.L2, string verdict = "ok", string antivirus = "clean", string? reason = null) =>
        new(verdict, level, [], "text", antivirus, false, null, reason);

    protected static async Task Done(HttpClient engine, JobTicket job, object result)
    {
        var response = await Report(engine, job, "done", new { result });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Uploads and takes the file through inspection and release.</summary>
    protected async Task<(Guid Document, Guid Version)> Publish(string name, byte[] bytes, Level level = Level.L2, string who = "member",
        Guid? documentId = null, int? baseVersion = null, InspectResult? scan = null, Guid? folderId = null)
    {
        var ids = await Upload(name, bytes, who, documentId: documentId, baseVersion: baseVersion, folderId: folderId);
        await RunInternal();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "inspect"))!, scan ?? Scan(level));
        await RunInternal();
        return ids;
    }

    protected async Task<Core.Documents.Version> Version(Guid id)
    {
        await using var db = Db();
        return await db.Versions.AsNoTracking().Include(v => v.Document).SingleAsync(v => v.Id == id);
    }

    /// <summary>Requests waiting for a row that this test holds.</summary>
    protected async Task<int> Blocked()
    {
        await using var db = Db();
        return (await db.Database.SqlQuery<int>($"""select count(*)::int as "Value" from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'""").ToListAsync()).Single();
    }
}
