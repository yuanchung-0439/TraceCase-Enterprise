using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TraceCase.Core;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Api.Endpoints;

/// <summary>
/// For the document engine only, on its own port. The engine never gets storage or database access:
/// it reads one file and writes pages through the lease it holds.
/// </summary>
static class InternalEndpoints
{
    const int PartLimit = 8 * 1024 * 1024;

    /// <summary>Uses the port that accepted the connection. The Host header would be easy to forge.</summary>
    public static void UsePortSeparation(this WebApplication app)
    {
        var port = app.Configuration.GetValue("Engine:Port", 8081);
        app.Use((http, next) =>
        {
            var path = http.Request.Path;
            if (path.StartsWithSegments("/health") || path.StartsWithSegments("/internal") == (http.Connection.LocalPort == port)) return next();
            throw new Fault("not_found", "找不到這個項目。", 404);
        });
    }

    public static void MapInternal(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/internal/jobs").ExcludeFromDescription().AllowAnonymous().AddEndpointFilter((call, next) =>
        {
            var expected = call.HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Engine:Token"];
            var given = call.HttpContext.Request.Headers.Authorization.ToString();
            if (string.IsNullOrEmpty(expected) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes("Bearer " + expected)))
                throw new Fault("engine_token", "引擎憑證不正確。", 401);
            return next(call);
        });

        jobs.MapPost("/claim", async (HttpContext http, JobQueue queue) =>
        {
            var request = await Read<ClaimRequest>(http);
            if (request.Kinds.Length == 0 || request.Kinds.Any(k => k is not ("inspect" or "preview")) || request.Wait is < 0 or > 30)
                throw new Fault("bad_claim", "引擎只能領取 inspect 與 preview，等待時間為 0 到 30 秒。", 422);
            var kinds = request.Kinds.Select(k => k == "inspect" ? JobKind.Inspect : JobKind.Preview).ToArray();
            if (await queue.Claim(kinds, TimeSpan.FromSeconds(request.Wait), http.RequestAborted) is not { } claimed) return Results.NoContent();
            var job = await queue.Check(claimed.Id, claimed.Lease!.Value);
            var policy = http.RequestServices.GetRequiredService<Policy>();
            // A preview follows the final level, which may be higher than what inspection found.
            var scan = job.Kind == JobKind.Preview ? job.Version.Findings?.Deserialize<InspectResult>(Contract.Json) : null;
            return Results.Json(new JobTicket(job.Id, job.Kind.ToString().ToLowerInvariant(), Contract.Schema, job.Lease!.Value,
                new($"/internal/jobs/{job.Id}/input", job.Version.Sha256!, job.Version.Size, job.Version.Document.Name), policy.ForEngine(),
                scan is null ? null : scan with { Level = job.Version.Level!.Value }, null, null, null), Contract.Json);
        });
        jobs.MapPost("/{id:guid}/beat", async (Guid id, HttpContext http, JobQueue queue) =>
        {
            await queue.Beat(id, Lease(http));
            return Results.NoContent();
        });
        jobs.MapPost("/{id:guid}/done", async (Guid id, HttpContext http, JobQueue queue, InspectionOutcome outcome) =>
        {
            var lease = Lease(http);
            if ((await queue.Check(id, lease)).Kind == JobKind.Preview) await outcome.Previewed(id, lease, (await Read<DoneReport<PreviewResult>>(http)).Result);
            else await outcome.Apply(id, lease, (await Read<DoneReport<InspectResult>>(http)).Result);
            return Results.NoContent();
        });
        jobs.MapPost("/{id:guid}/fail", async (Guid id, HttpContext http, InspectionOutcome outcome) =>
        {
            var lease = Lease(http);
            var report = await Read<FailReport>(http);
            await outcome.Fail(id, lease, report.Code, report.Retry);
            return Results.NoContent();
        });
        jobs.MapGet("/{id:guid}/input", async (Guid id, HttpContext http, JobQueue queue, ObjectStore objects) =>
        {
            var version = (await queue.Check(id, Lease(http))).Version;
            // Tells a lost file apart from storage that is down for a moment.
            try { return Results.Stream(await objects.Open(version.Zone, version.ObjectKey!, http.RequestAborted)); }
            catch (ObjectMissing) { throw new Fault("object_missing", "儲存區找不到這個檔案。", 410); }
        });
        jobs.MapPut("/{id:guid}/parts/{number:int}", async (Guid id, int number, HttpContext http, JobQueue queue, ObjectStore objects) =>
        {
            var job = await queue.Check(id, Lease(http));
            if (job.Kind != JobKind.Preview || number is < 1 or > Core.Documents.Version.MaxPages) throw BadPart(422);
            if (http.Request.ContentLength is not (> 0 and <= PartLimit)) throw BadPart(413);
            http.Request.EnableBuffering(64 * 1024, PartLimit);
            try { using var parsed = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted); }
            catch (JsonException) { throw BadPart(422); }
            http.Request.Body.Position = 0;
            await objects.Write(job.Version.Zone, job.Version.PageKey(number), http.Request.Body, http.RequestAborted);
            return Results.NoContent();
        });
    }

    static Fault BadPart(int status) => new("bad_part", "預覽頁需為 8 MB 以內的 JSON，編號 1 到 100。", status);

    static Guid Lease(HttpContext http) => Guid.TryParse(http.Request.Headers["X-Lease"], out var lease) ? lease : Guid.Empty;

    static async Task<T> Read<T>(HttpContext http)
    {
        try { return await http.Request.ReadFromJsonAsync<T>(Contract.Json, http.RequestAborted) ?? throw new JsonException(); }
        catch (JsonException) { throw new Fault("bad_report", "回報內容不符合工作契約。", 422); }
    }
}
