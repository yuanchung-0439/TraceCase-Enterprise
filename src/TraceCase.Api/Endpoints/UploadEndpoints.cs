using TraceCase.Core.Documents;

namespace TraceCase.Api.Endpoints;

public sealed record UploadView(Guid Id, int ChunkSize, int Chunks, IReadOnlyList<int> Received);
public sealed record CompleteInput(string? Sha256 = null);
public sealed record UploadedView(Guid DocumentId, Guid VersionId, int Number, Safety Safety);

static class UploadEndpoints
{
    public static void MapUploads(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/uploads", async (UploadInput input, UploadService uploads, HttpContext http) =>
            View(await uploads.Begin(http.PersonId(), input)));
        app.MapGet("/api/uploads/{id:guid}", async (Guid id, UploadService uploads, HttpContext http) =>
            View(await uploads.Find(http.PersonId(), id)));
        app.MapPut("/api/uploads/{id:guid}/chunks/{number:int}", async (Guid id, int number, UploadService uploads, HttpContext http) =>
        {
            var upload = await uploads.Find(http.PersonId(), id);
            if (http.Request.ContentLength != UploadService.ExpectedLength(upload, number))
                throw new Core.Fault("size_mismatch", "分塊大小不符，請重新上傳這個檔案。", 422);
            // Spools to a temporary file, so slow senders do not hold 8 MB of memory each.
            http.Request.EnableBuffering(64 * 1024, UploadService.ChunkSize);
            await http.Request.Body.CopyToAsync(Stream.Null, http.RequestAborted);
            http.Request.Body.Position = 0;
            await uploads.PutChunk(upload, number, http.Request.Body);
            return Results.NoContent();
        });
        app.MapPost("/api/uploads/{id:guid}/complete", async (Guid id, CompleteInput input, UploadService uploads, HttpContext http) =>
        {
            var version = await uploads.Complete(http.PersonId(), id, input.Sha256);
            return new UploadedView(version.DocumentId, version.Id, version.Number, version.Safety);
        });
    }

    static UploadView View(Upload upload) =>
        new(upload.Id, UploadService.ChunkSize, UploadService.Chunks(upload.Size), [.. upload.Parts.Select(p => p.Number).Order()]);
}
