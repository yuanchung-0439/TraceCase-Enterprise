using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class JobTests(Fixture fixture) : PipelineTest(fixture)
{
    async Task<JobTicket> Ready(HttpClient engine, byte[]? bytes = null)
    {
        await Upload("a.txt", bytes ?? "abc"u8.ToArray());
        await RunInternal();
        return (await Claim(engine))!;
    }

    [Fact]
    public async Task Two_workers_never_hold_the_same_job()
    {
        await using (var db = Db())
        {
            var version = await db.Versions.FirstAsync();
            for (var i = 0; i < 20; i++) db.Jobs.Add(new() { Kind = JobKind.Inspect, VersionId = version.Id, AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            version.Sha256 = new string('0', 64);
            await db.SaveChangesAsync();
        }
        var engines = new[] { Engine(Main), Engine(Api()) };
        var claimed = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            List<Guid> mine = [];
            while (await Claim(engines[i % 2]) is { } job) mine.Add(job.Id);
            return mine;
        }));
        Assert.Equal((20, 20), (claimed.Sum(c => c.Count), claimed.SelectMany(c => c).Distinct().Count()));
    }

    [Fact]
    public async Task An_expired_lease_is_reassigned_and_the_old_report_is_refused()
    {
        var engine = Engine(Main);
        var first = await Ready(engine);
        Clock.Offset += TimeSpan.FromSeconds(100);
        Assert.Equal(HttpStatusCode.NoContent, (await Report(engine, first, "beat")).StatusCode);
        Clock.Offset += TimeSpan.FromSeconds(100);
        Assert.Null(await Claim(engine)); // The heartbeat extended it.
        Clock.Offset += TimeSpan.FromSeconds(30);
        var second = (await Claim(engine))!;
        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Lease, second.Lease);
        foreach (var verb in new[] { "beat", "done", "fail" })
            await Refused(409, "lease_lost", Report(engine, first, verb, verb == "fail" ? new FailReport("crash", true) : new { result = Scan() }));
        await Done(engine, second, Scan());
        await Refused(409, "lease_lost", Report(engine, second, "done", new { result = Scan(Level.L1) }));
    }

    [Fact]
    public async Task Input_and_parts_require_the_current_lease()
    {
        var engine = Engine(Main);
        var bytes = RandomNumberGenerator.GetBytes(100_000);
        var job = await Ready(engine, bytes);
        Assert.Equal((Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength, "a.txt"), (job.Input.Sha256, job.Input.Size, job.Input.Name));

        async Task<HttpResponseMessage> Send(HttpMethod method, string path, Guid? lease, HttpContent? content = null)
        {
            var request = new HttpRequestMessage(method, path) { Content = content };
            if (lease is not null) request.Headers.Add("X-Lease", lease.ToString());
            return await engine.SendAsync(request);
        }
        await Refused(409, "lease_lost", Send(HttpMethod.Get, job.Input.Url, null));
        await Refused(409, "lease_lost", Send(HttpMethod.Get, job.Input.Url, Guid.NewGuid()));
        Assert.Equal(bytes, await (await Send(HttpMethod.Get, job.Input.Url, job.Lease)).Content.ReadAsByteArrayAsync());
        // Only a preview has pages.
        await Refused(422, "bad_part", Send(HttpMethod.Put, $"/internal/jobs/{job.Id}/parts/1", job.Lease, JsonContent.Create(new { })));

        await Done(engine, job, Scan());
        await RunInternal();
        var preview = (await Claim(engine))!;
        Assert.Equal(("preview", "ok"), (preview.Kind, preview.Scan!.Verdict));
        Assert.Equal(bytes, await (await Send(HttpMethod.Get, preview.Input.Url, preview.Lease)).Content.ReadAsByteArrayAsync());
        var part = $"/internal/jobs/{preview.Id}/parts/";
        await Refused(422, "bad_part", Send(HttpMethod.Put, part + 101, preview.Lease, JsonContent.Create(new { })));
        await Refused(422, "bad_part", Send(HttpMethod.Put, part + 1, preview.Lease, new StringContent("not json")));
        await Refused(413, "bad_part", Send(HttpMethod.Put, part + 1, preview.Lease, new StringContent('"' + new string('x', 8 * 1024 * 1024) + '"')));
        await Refused(409, "lease_lost", Send(HttpMethod.Put, part + 1, Guid.NewGuid(), JsonContent.Create(new { })));
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, part + 1, preview.Lease, JsonContent.Create(new { mode = "text" }))).StatusCode);
        await Done(engine, preview, new PreviewResult(1, null));
        await using var db = Db();
        var version = await db.Versions.SingleAsync(v => v.Document.Name == "a.txt");
        Assert.Equal(1, version.PreviewPages);
        using var stored = new StreamReader(await Fixture.Objects.Open(Zone.L2, version.PageKey(1)));
        Assert.Equal("""{"mode":"text"}""", await stored.ReadToEndAsync());
    }

    [Fact]
    public async Task Internal_routes_need_the_private_port_and_the_token()
    {
        var body = new { kinds = new[] { "inspect" }, wait = 0 };
        await Refused(404, "not_found", Engine(Main, port: "8080").PostAsJsonAsync("/internal/jobs/claim", body));
        var spoofed = Engine(Main, port: "8080");
        spoofed.DefaultRequestHeaders.Host = "localhost:8081";
        await Refused(404, "not_found", spoofed.PostAsJsonAsync("/internal/jobs/claim", body));
        await Refused(401, "engine_token", Engine(Main, "wrong").PostAsJsonAsync("/internal/jobs/claim", body));
        await Refused(404, "not_found", Engine(Main).GetAsync("/api/auth/options")); // And nothing else is on the private port.
        Assert.Equal(HttpStatusCode.OK, (await Engine(Main).GetAsync("/health/live")).StatusCode);
        await Refused(422, "bad_claim", Engine(Main).PostAsJsonAsync("/internal/jobs/claim", new { kinds = new[] { "release" }, wait = 0 }));
    }

    [Fact]
    public async Task Abandoned_uploads_are_removed_after_a_day()
    {
        var client = await As("member");
        async Task<Guid> Begin() => (await Json(await client.PostAsJsonAsync("/api/uploads", new { spaceId = World.FinanceSpace.Id, name = "a.txt", size = 3 }))).GetProperty("id").GetGuid();
        var old = await Begin();
        await client.PutAsync($"/api/uploads/{old}/chunks/1", new ByteArrayContent("abc"u8.ToArray()));
        Clock.Offset += TimeSpan.FromHours(25);
        SignOutAll();
        var finished = await Upload("b.txt", "abc"u8.ToArray());
        await using (var scope = Main.Services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<JobRunner>().CleanUp();
        await using var db = Db();
        Assert.Equal([finished.Version], await db.Uploads.Select(u => u.VersionId!.Value).ToListAsync());
        Assert.Equal(0, await db.UploadParts.CountAsync(p => p.UploadId == old));
    }
}
