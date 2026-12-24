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
    internal sealed record Copy(Zone Zone, string Key, string Sha256, long Size, string Name);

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
        var (key, sha256, size) = file.LongTermAt is null ? (file.SignedKey!, file.SignedSha256!, file.SignedSize) : (file.ExtendedKey!, file.ExtendedSha256!, file.ExtendedSize);
        return new(version.Zone, key, sha256, size, Path.GetFileNameWithoutExtension(version.Document.Name) + "（已簽章）.pdf");
    }

    /// <summary>What people outside get: the signed PDF when there is one.</summary>
    internal static async Task<Copy> Official(TraceDb db, Version version) =>
        await Find(db, version, await db.Renditions.AnyAsync(r => r.VersionId == version.Id && r.SignedAt != null));

    /// <summary>Reads the whole file before the first byte leaves. Looks twice, because lowering the level may just have moved it. Null when it is damaged.</summary>
    internal static async Task<Copy?> Checked(ObjectStore objects, Func<Task<Copy?>> find, CancellationToken stop)
    {
        Copy? last = null;
        for (var i = 0; i < 2 && await find() is { } file && file != last; i++)
        {
            if (await Intact(objects, file, stop)) return file;
            last = file;
        }
        return null;
    }

    static async Task Send(string token, DocumentService documents, ObjectStore objects, AuditLog audit, TraceDb db, TimeProvider clock, HttpContext http)
    {
        Ticket ticket;
        try { ticket = JsonSerializer.Deserialize<Ticket>(Protector(http).Unprotect(token))!; }
        catch (CryptographicException) { throw AccessPolicy.Missing(); }
        if (ticket.Person != http.PersonId() || ticket.Until < clock.GetUtcNow()) throw AccessPolicy.Missing();
        Version version = null!;

        async Task Log(string action, string result, object detail)
        {
            audit.Append(new(ticket.Person, action, result, version.Document.SpaceId, version.DocumentId, version.Id, detail));
            await db.SaveChangesAsync(CancellationToken.None);
        }

        var file = await Checked(objects, async () => await Find(db, version = await documents.DemandDownload(ticket.Person, ticket.Version, ticket.Purpose), ticket.Signed), http.RequestAborted);
        if (file is null)
        {
            await Log("download.start", "integrity", new { ticket.Purpose });
            throw new Fault("integrity", "檔案內容與紀錄不符，已停止下載。請通知平台管理員。");
        }
        var pass = await documents.Spend(ticket.Person, version);
        await using var content = await objects.Open(file.Zone, file.Key, http.RequestAborted);
        await Log("download.start", "ok", new { ticket.Purpose, ticket.Signed, approval = pass, level = LevelRules.Of(version).ToString() });
        await Transfer(http, content, file, () => documents.DemandDownload(ticket.Person, ticket.Version, ticket.Purpose, pass), (result, bytes) => Log("download.end", result, new { bytes }));
    }

    /// <summary>Asks again every 16 MiB whether it is still allowed, and breaks off when it is not.</summary>
    internal static async Task Transfer(HttpContext http, Stream content, Copy file, Func<Task> allowed, Func<string, long, Task> ended)
    {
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
                await allowed();
            }
            if (sent == file.Size) result = "ok";
        }
        catch (Exception e) when (e is Fault or OperationCanceledException or IOException) { http.Abort(); }
        finally { await ended(result, sent); }
    }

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
