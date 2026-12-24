using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using TraceCase.Core;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Search;
using TraceCase.Core.Signing;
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
        var (engine, editor) = (app.Configuration.GetValue("Engine:Port", 8081), app.Configuration.GetValue("Editing:Port", 8082));
        app.Use((http, next) =>
        {
            var path = http.Request.Path;
            var port = http.Connection.LocalPort;
            if (path.StartsWithSegments("/health") || path.StartsWithSegments("/internal") == (port == engine) && path.StartsWithSegments("/wopi") == (port == editor)) return next();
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

        jobs.MapPost("/claim", async (HttpContext http, JobQueue queue, SealOutcome seals, IServiceScopeFactory scopes, ILogger<JobTicket> log) =>
        {
            var request = await Read<ClaimRequest>(http);
            var kinds = Kinds.Where(k => request.Kinds.Contains(Name(k))).ToArray();
            if (kinds.Length == 0 || kinds.Length != request.Kinds.Distinct().Count() || request.Wait is < 0 or > 30)
                throw new Fault("bad_claim", $"引擎只能領取 {string.Join("、", Kinds.Select(Name))}，等待時間為 0 到 30 秒。", 422);
            if (await queue.Claim(kinds, TimeSpan.FromSeconds(request.Wait), http.RequestAborted) is not { } claimed) return Results.NoContent();
            var job = await queue.Check(claimed.Id, claimed.Lease!.Value);
            var policy = http.RequestServices.GetRequiredService<Policy>();
            // A preview follows the final level, which may be higher than what inspection found.
            var scan = job.Kind == JobKind.Preview ? job.Version.Findings?.Deserialize<InspectResult>(Contract.Json) : null;
            var ticket = new JobTicket(job.Id, Name(job.Kind), Contract.Schema, job.Lease!.Value,
                new($"/internal/jobs/{job.Id}/input", job.Version.Sha256!, job.Version.Size, job.Version.Document.Name), policy.ForEngine(),
                scan is null ? null : scan with { Level = job.Version.Level!.Value }, null, null, null, null);
            if (job.ApprovalId is null) return Results.Json(ticket, Contract.Json);
            try { return Results.Json(await seals.Ticket(job, ticket), Contract.Json); }
            catch (Exception e) when (e is IOException or InvalidOperationException or CryptographicException or HttpRequestException or Amazon.Runtime.AmazonServiceException)
            {
                // The certificate files or the lists of revoked certificates cannot be read right now. Not the document's fault, so the case waits.
                log.LogError(e, "Cannot prepare job {Job}", job.Id);
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<InspectionOutcome>().Fail(job.Id, job.Lease!.Value, InspectionOutcome.Outage, true);
                return Results.NoContent();
            }
        });
        jobs.MapPost("/{id:guid}/beat", async (Guid id, HttpContext http, JobQueue queue) =>
        {
            await queue.Beat(id, Lease(http));
            return Results.NoContent();
        });
        jobs.MapPost("/{id:guid}/done", async (Guid id, HttpContext http, JobQueue queue, InspectionOutcome outcome, SealOutcome seals) =>
        {
            var lease = Lease(http);
            async Task<T> Result<T>() => (await Read<DoneReport<T>>(http)).Result;
            await ((await queue.Check(id, lease)).Kind switch
            {
                JobKind.Preview => outcome.Previewed(id, lease, await Result<PreviewResult>()),
                JobKind.Render => seals.Rendered(id, lease, await Result<RenderResult>()),
                JobKind.Seal => seals.SealPrepared(id, lease, await Result<SealResult>()),
                JobKind.VerifyPersonal => seals.SignedByPerson(id, lease, await Result<PersonalResult>()),
                JobKind.Extend => seals.ExtendPrepared(id, lease, await Result<SealResult>()),
                JobKind.Verify => seals.Verified(id, lease, await Result<VerifyResult>()),
                _ => outcome.Apply(id, lease, await Result<InspectResult>()),
            });
            return Results.NoContent();
        });
        jobs.MapPost("/{id:guid}/fail", async (Guid id, HttpContext http, InspectionOutcome outcome) =>
        {
            var lease = Lease(http);
            var report = await Read<FailReport>(http);
            await outcome.Fail(id, lease, report.Code, report.Retry);
            return Results.NoContent();
        });
        jobs.MapGet("/{id:guid}/{what:regex(^(input|previous)$)}", async (Guid id, string what, HttpContext http, JobQueue queue, SealOutcome seals, ObjectStore objects) =>
        {
            var (zone, key) = await seals.Source(await queue.Check(id, Lease(http)), what == "previous");
            // Tells a lost file apart from storage that is down for a moment.
            try { return Results.Stream(await objects.Open(zone, key, http.RequestAborted)); }
            catch (ObjectMissing) { throw new Fault("object_missing", "儲存區找不到這個檔案。", 410); }
        });
        jobs.MapPut("/{id:guid}/output/{name}", async (Guid id, string name, HttpContext http, JobQueue queue, ObjectStore objects) =>
        {
            var job = await queue.Check(id, Lease(http));
            var (key, limit) = SealOutcome.Output(job, name);
            if (http.Request.ContentLength is not { } size || size <= 0 || size > limit) throw new Fault("bad_output", "檔案太大，或沒有內容。", 413);
            await objects.Write(job.Version.Zone, key, http.Request.Body, http.RequestAborted);
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(SealOutcome.PdfLimit));
        jobs.MapPut("/{id:guid}/parts/{number:int}", async (Guid id, int number, HttpContext http, JobQueue queue, ObjectStore objects, SearchService search) =>
        {
            var job = await queue.Check(id, Lease(http));
            if (job.Kind != JobKind.Preview || number is < 1 or > Core.Documents.Version.MaxPages) throw BadPart(422);
            if (http.Request.ContentLength is not (> 0 and <= PartLimit)) throw BadPart(413);
            http.Request.EnableBuffering(64 * 1024, PartLimit);
            var text = "";
            try
            {
                using var parsed = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                if (parsed.RootElement.TryGetProperty("search", out var words)) text = words.GetString() ?? "";
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { throw BadPart(422); }
            if (text.Length > Passage.Limit) throw BadPart(413);
            http.Request.Body.Position = 0;
            await objects.Write(job.Version.Zone, job.Version.PageKey(number), http.Request.Body, http.RequestAborted);
            await search.Index(job.VersionId, number, text);
            return Results.NoContent();
        });
    }

    static readonly JobKind[] Kinds = [JobKind.Inspect, JobKind.Preview, JobKind.Render, JobKind.Seal, JobKind.Verify, JobKind.VerifyPersonal, JobKind.Extend];
    static string Name(JobKind kind) => kind.ToString().ToLowerInvariant();

    static Fault BadPart(int status) => new("bad_part", "預覽頁需為 8 MB 以內的 JSON，編號 1 到 100。", status);

    static Guid Lease(HttpContext http) => Guid.TryParse(http.Request.Headers["X-Lease"], out var lease) ? lease : Guid.Empty;

    static async Task<T> Read<T>(HttpContext http)
    {
        try { return await http.Request.ReadFromJsonAsync<T>(Contract.Json, http.RequestAborted) ?? throw new JsonException(); }
        catch (JsonException) { throw new Fault("bad_report", "回報內容不符合工作契約。", 422); }
    }
}
