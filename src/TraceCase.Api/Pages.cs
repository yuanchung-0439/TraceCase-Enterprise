using TraceCase.Core.Access;

namespace TraceCase.Api;

/// <summary>The browser interface: one HTML page, and its script and styles under /assets.</summary>
static class Pages
{
    public static void MapPages(this WebApplication app)
    {
        app.MapFallback("/api/{**path}", IResult () => throw AccessPolicy.Missing()).ExcludeFromDescription();
        app.MapFallback(async (HttpContext http) =>
        {
            Headers(http.Response);
            http.Response.ContentType = "text/html; charset=utf-8";
            await http.Response.SendFileAsync(app.Environment.WebRootFileProvider.GetFileInfo("index.html"), http.RequestAborted);
        }).AllowAnonymous().ExcludeFromDescription();
    }

    public static void Headers(HttpResponse response)
    {
        var headers = response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        // Fonts carry a hash in their name. The other names never change, so the browser asks each time and usually gets a short "not modified".
        headers.CacheControl = response.HttpContext.Request.Path.StartsWithSegments("/assets/fonts") && response.ContentType == "font/woff2" ? "public, max-age=31536000, immutable" : "no-cache";
    }
}
