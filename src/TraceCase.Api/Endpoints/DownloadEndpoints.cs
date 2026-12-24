using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Api.Endpoints;

public sealed record DownloadInput(string? Purpose = null);
public sealed record DownloadLink(string Url);

/// <summary>
/// Two steps, so the browser itself saves the file and a 5 GB download never sits in page memory.
/// The link is encrypted, works for one person and must be used within a minute.
/// </summary>
static class DownloadEndpoints
{
    sealed record Ticket(Guid Person, Guid Version, string? Purpose, DateTimeOffset Until, bool Signed = false);
    sealed record Copy(Zone Zone, string Key, string Sha256, long Size, string Name);

    const int CheckEvery = 16 * 1024 * 1024;
    static readonly TimeSpan Valid = TimeSpan.FromMinutes(1);

    static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("download");

    public static void MapDownloads(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/versions/{id:guid}/download", (Guid id, DownloadInput input, DocumentService documents, TraceDb db, TimeProvider clock, HttpContext http) =>
            Link(id, input, false, documents, db, clock, http));
        app.MapPost("/api/versions/{id:guid}/signed", (Guid id, DownloadInput input, DocumentService documents, TraceDb db, TimeProvider clock, HttpContext http) =>
            Link(id, input, true, documents, db, clock, http));
        app.MapGet("/api/downloads/{token}", Send).ExcludeFromDescription();
    }

    static async Task<DownloadLink> Link(Guid id, DownloadInput input, bool signed, DocumentService documents, TraceDb db, TimeProvider clock, HttpContext http)
    {
        await Find(db, await documents.DemandDownload(http.PersonId(), id, input.Purpose), signed);
        var purpose = string.IsNullOrWhiteSpace(input.Purpose) ? null : Organization.Text(input.Purpose, "下載用途", 200);
        var ticket = JsonSerializer.Serialize(new Ticket(http.PersonId(), id, purpose, clock.GetUtcNow() + Valid, signed));
        return new("/api/downloads/" + Protector(http).Protect(ticket));
    }

    /// <summary>The uploaded file, or the PDF with the company's signature. Both follow the same rules.</summary>
    static async Task<Copy> Find(TraceDb db, Version version, bool signed)
    {
        if (!signed) return new(version.Zone, version.ObjectKey!, version.Sha256!, version.Size, version.Document.Name);
        var file = await db.Renditions.AsNoTracking().SingleOrDefaultAsync(r => r.VersionId == version.Id && r.SignedAt != null) ?? throw AccessPolicy.Missing();
        return new(version.Zone, file.SignedKey!, file.SignedSha256!, file.SignedSize, Path.GetFileNameWithoutExtension(version.Document.Name) + "（已簽章）.pdf");
    }

    static async Task Send(string token, DocumentService documents, ObjectStore objects, AuditLog audit, TraceDb db, TimeProvider clock, HttpContext http)
    {
        Ticket ticket;
        try { ticket = JsonSerializer.Deserialize<Ticket>(Protector(http).Unprotect(token))!; }
        catch (CryptographicException) { throw AccessPolicy.Missing(); }
        if (ticket.Person != http.PersonId() || ticket.Until < clock.GetUtcNow()) throw AccessPolicy.Missing();
        var version = await documents.DemandDownload(ticket.Person, ticket.Version, ticket.Purpose);
        var file = await Find(db, version, ticket.Signed);

        async Task Log(string action, string result, object detail)
        {
            audit.Append(new(ticket.Person, action, result, version.Document.SpaceId, version.DocumentId, version.Id, detail));
            await db.SaveChangesAsync(CancellationToken.None);
        }

        if (!await Intact(objects, file, http.RequestAborted))
        {
            // Lowering the level may just have moved it, so look once more.
            version = await documents.DemandDownload(ticket.Person, ticket.Version, ticket.Purpose);
            var again = await Find(db, version, ticket.Signed);
            if (again == file || !await Intact(objects, again, http.RequestAborted))
            {
                await Log("download.start", "integrity", new { ticket.Purpose });
                throw new Fault("integrity", "檔案內容與紀錄不符，已停止下載。請通知平台管理員。");
            }
            file = again;
        }
        var pass = await documents.Spend(ticket.Person, version);
        await using var content = await objects.Open(file.Zone, file.Key, http.RequestAborted);
        await Log("download.start", "ok", new { ticket.Purpose, ticket.Signed, approval = pass });

        var headers = http.Response.Headers;
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(file.Name);
        (headers.ContentDisposition, headers.ContentType, headers.ContentLength) = (disposition.ToString(), "application/octet-stream", file.Size);
        (headers.XContentTypeOptions, headers.CacheControl) = ("nosniff", "no-store");

        long sent = 0;
        var result = "interrupted";
        try
        {
            var buffer = new byte[128 * 1024];
            var checkAt = (long)CheckEvery;
            int read;
            while ((read = await content.ReadAsync(buffer, http.RequestAborted)) > 0)
            {
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
                sent += read;
                if (sent < checkAt) continue;
                checkAt += CheckEvery;
                await documents.DemandDownload(ticket.Person, ticket.Version, ticket.Purpose, pass);
            }
            if (sent == file.Size) result = "ok";
        }
        catch (Exception e) when (e is Fault or OperationCanceledException or IOException) { http.Abort(); }
        finally { await Log("download.end", result, new { bytes = sent }); }
    }

    /// <summary>Reads the whole file once before the first byte leaves, because a sent byte cannot be taken back.</summary>
    static async Task<bool> Intact(ObjectStore objects, Copy file, CancellationToken stop)
    {
        try
        {
            await using var content = await objects.Open(file.Zone, file.Key, stop);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, stop)) == file.Sha256;
        }
        catch (ObjectMissing) { return false; }
    }
}
