using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Sharing;
using TraceCase.Core.Storage;

namespace TraceCase.Api.Endpoints;

public sealed record LinkAddress(string Url);
public sealed record LinkView(Guid Id, int Version, string Recipient, DateTimeOffset ExpiresAt, int MaxDownloads, int Downloads, bool Live, bool Revoked, string CreatedBy, Guid? ApprovalId, DateTimeOffset CreatedAt);

/// <summary>
/// The only way in without an account. A plain page without script, so it also works on locked-down computers,
/// and link previews in chat programs cannot use up a download.
/// </summary>
static class ExternalEndpoints
{
    const string Limit = "outside", Route = "/s/{**token}";
    public const string Prefix = "/s";

    public static void AddOutside(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(services => services.GetRequiredService<IConfiguration>().GetSection("External").Get<ExternalSettings>() ?? new());
        // Addresses contain the key to the file, so requests are not logged one by one. The audit log has them.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // shortcut: each server counts for itself, so two servers allow twice as many. The key is 256 bits long, this only stops noise.
        builder.Services.AddRateLimiter(o =>
        {
            o.AddPolicy(Limit, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "",
                _ => new() { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
            o.OnRejected = async (context, _) => await Page(context.HttpContext, 429, "請稍後再試", "<p>短時間內的請求太多。請等一分鐘再重新開啟連結。</p>");
        });
    }

    /// <summary>Otherwise everybody would share the proxy's address, or could make one up.</summary>
    public static void UseTrustedProxy(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<ExternalSettings>();
        if (settings is { Enabled: true, On: false }) app.Logger.LogWarning("Outside sharing stays off because External:BaseUrl is not an https address.");
        if (settings.TrustedProxy.Length == 0) return;
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var part in settings.TrustedProxy.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (part.Contains('/')) options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(part));
            else options.KnownProxies.Add(IPAddress.Parse(part));
        app.UseForwardedHeaders(options);
    }

    public static void MapExternal(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/versions/{id:guid}/links", async (Guid id, ExternalTerms input, ExternalLinkService links, HttpContext http) =>
            new LinkAddress(await links.Create(http.PersonId(), id, input)));
        app.MapPost("/api/approvals/{id:guid}/link", async (Guid id, ExternalLinkService links, HttpContext http) => new LinkAddress(await links.Renew(http.PersonId(), id)));
        app.MapGet("/api/documents/{id:guid}/links", async (Guid id, ExternalLinkService links, TraceDb db, HttpContext http) =>
        {
            var found = await links.List(http.PersonId(), id);
            var creators = found.Select(l => l.CreatedById).Distinct().ToList();
            var names = await db.People.Where(p => creators.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
            return found.Select(l => new LinkView(l.Id, l.Version.Number, l.Recipient, l.ExpiresAt, l.MaxDownloads, l.Downloads, links.Live(l), l.RevokedAt is not null, names[l.CreatedById], l.ApprovalId, l.CreatedAt)).ToList();
        });
        app.MapDelete("/api/links/{id:guid}", async (Guid id, ExternalLinkService links, HttpContext http) =>
        {
            await links.Revoke(http.PersonId(), id);
            return Results.NoContent();
        });

        app.MapGet(Route, async (string? token, ExternalLinkService links, TraceDb db, HttpContext http) =>
        {
            if (await links.Find(token) is not { } link) { await Gone(http); return; }
            var file = await DownloadEndpoints.Official(db, link.Version);
            // Posts to the address of this page, which therefore does not have to contain it.
            await Page(http, 200, "有一個檔案要給你", $"""
                <div class="file"><strong>{WebUtility.HtmlEncode(file.Name)}</strong><span>{Size(file.Size)}</span></div>
                <form method="post"><button>下載檔案</button></form>
                <p class="note">連結有期限和下載次數限制。請下載後自行保存，不要轉寄這個連結。</p>
                """);
        }).AllowAnonymous().RequireRateLimiting(Limit).ExcludeFromDescription();
        app.MapPost(Route, Send).AllowAnonymous().RequireRateLimiting(Limit).ExcludeFromDescription();
    }

    static async Task Send(string? token, ExternalLinkService links, ObjectStore objects, AuditLog audit, TraceDb db, HttpContext http)
    {
        if (await links.Find(token) is not { } link) { await Gone(http); return; }
        var version = link.Version;

        async Task Log(string action, string result, object detail)
        {
            audit.Append(new(null, action, result, version.Document.SpaceId, version.DocumentId, version.Id, detail));
            await db.SaveChangesAsync(CancellationToken.None);
        }

        var file = await DownloadEndpoints.Checked(objects, async () => await links.Find(token) is { } now ? await DownloadEndpoints.Official(db, now.Version) : null, http.RequestAborted);
        if (file is null) await Log("external.start", "integrity", new { link = link.Id });
        if (file is null || !await links.Take(link)) { await Gone(http); return; }
        await using var content = await objects.Open(file.Zone, file.Key, http.RequestAborted);
        await Log("external.start", "ok", new { link = link.Id, link.Recipient, from = http.Connection.RemoteIpAddress?.ToString() });
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        await DownloadEndpoints.Transfer(http, content, file,
            async () => { if (await links.Find(token, taken: true) is null) throw AccessPolicy.Missing(); },
            (result, bytes) => Log("external.end", result, new { link = link.Id, bytes }));
    }

    static Task Gone(HttpContext http) =>
        Page(http, 404, "這個連結無法使用", "<p>連結可能已經到期、達到下載次數，或網址不完整。請聯絡提供連結給你的人，取得新的連結。</p>");

    static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} 位元組",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024 * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    static async Task Page(HttpContext http, int status, string title, string body)
    {
        Pages.Headers(http.Response);
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/html; charset=utf-8";
        (http.Response.Headers.CacheControl, http.Response.Headers["Referrer-Policy"], http.Response.Headers["X-Robots-Tag"]) = ("no-store", "no-referrer", "noindex");
        await http.Response.WriteAsync($"""
            <!doctype html>
            <html lang="zh-Hant"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>{title}</title>
            <link rel="stylesheet" href="/assets/outside.css"></head>
            <body><main><div class="brand">TraceCase</div><h1>{title}</h1>{body}</main></body></html>
            """, http.RequestAborted);
    }
}
