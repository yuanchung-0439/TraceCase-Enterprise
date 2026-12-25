using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using TraceCase.Core;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;

namespace TraceCase.Api;

static class Access
{
    const string SessionClaim = "sid", ConfirmItem = "confirm";

    public static Actor Actor(this HttpContext http) =>
        (Actor?)http.Items[typeof(Actor)] ?? throw new InvalidOperationException("This endpoint needs a signed-in person.");

    public static Guid PersonId(this HttpContext http) => http.Actor().Id;

    public static TBuilder RequireDuty<TBuilder>(this TBuilder builder, Duty duty) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((call, next) => (call.HttpContext.Actor().Duties & duty) != 0
            ? next(call)
            : throw new Fault("duty_required", "此功能需要對應的平台職責，請洽平台管理員。", 403));

    public static uint Revision(this HttpContext http)
    {
        var match = http.Request.GetTypedHeaders().IfMatch;
        return match is [var tag] && uint.TryParse(tag.Tag.AsSpan().Trim('"'), out var revision)
            ? revision
            : throw new Fault("revision_required", "缺少資料版本，請重新整理頁面後再試。", 428);
    }

    static ClaimsPrincipal Principal(Guid session) =>
        new(new ClaimsIdentity([new(SessionClaim, session.ToString())], CookieAuthenticationDefaults.AuthenticationScheme));

    public static Task SignIn(HttpContext http, Session session) => http.SignInAsync(Principal(session.Id));

    /// <summary>Sends someone who is already signed in to prove it again. The session travels in the protected state.</summary>
    public static AuthenticationProperties Confirmation(Actor actor, string to) =>
        new OpenIdConnectChallengeProperties { RedirectUri = to, Prompt = "login", MaxAge = TimeSpan.Zero, Items = { [ConfirmItem] = actor.SessionId.ToString() } };

    /// <summary>What a page asks for by itself. It must not keep the session of someone who has left the desk.</summary>
    static bool Unattended(HttpRequest request) => request.Path == Endpoints.NoticeEndpoints.EventsPath || request.Headers.ContainsKey("X-Background");

    public static void AddPlatformAccess(this WebApplicationBuilder builder)
    {
        var signIn = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = "tracecase";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.ExpireTimeSpan = Core.Directory.SignIn.Longest;
            o.SlidingExpiration = false;
            o.Events.OnValidatePrincipal = async context =>
            {
                var actor = Guid.TryParse(context.Principal?.FindFirstValue(SessionClaim), out var id)
                    ? await context.HttpContext.RequestServices.GetRequiredService<SignIn>().Resume(id, !Unattended(context.HttpContext.Request))
                    : null;
                if (actor is null) context.RejectPrincipal();
                else context.HttpContext.Items[typeof(Actor)] = actor;
            };
            o.Events.OnRedirectToLogin = context => FaultHandler.Write(context.HttpContext, new("signed_out", "尚未登入或登入已逾時，請重新登入。", 401));
        });
        // Every endpoint needs a session unless it says otherwise.
        builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        var oidc = builder.Configuration.GetSection("Oidc");
        if (string.IsNullOrEmpty(oidc["Authority"])) return;
        signIn.AddOpenIdConnect(o =>
        {
            o.Authority = oidc["Authority"];
            // Nobody can listen in on this computer itself, and a test provider there has no certificate.
            o.RequireHttpsMetadata = !new Uri(oidc["Authority"]!).IsLoopback;
            // Behind the entrance the request does not show the address that people use.
            o.Events.OnRedirectToIdentityProvider = context =>
            {
                context.ProtocolMessage.RedirectUri = context.HttpContext.RequestServices.GetRequiredService<PublicAddress>().Url + context.Options.CallbackPath;
                return Task.CompletedTask;
            };
            o.ClientId = oidc["ClientId"];
            o.ClientSecret = oidc["ClientSecret"];
            o.ResponseType = "code";
            o.ResponseMode = "query"; // A cross-site form post would fail the marker header check.
            o.Events.OnTokenValidated = async context =>
            {
                var service = context.HttpContext.RequestServices.GetRequiredService<SignIn>();
                var token = context.SecurityToken;
                if (context.Properties?.Items.TryGetValue(ConfirmItem, out var confirming) == true)
                {
                    var session = Guid.Parse(confirming!);
                    await service.ConfirmExternal(session, token.Issuer, token.Subject,
                        long.TryParse(token.Claims.FirstOrDefault(c => c.Type == "auth_time")?.Value, out var at) ? DateTimeOffset.FromUnixTimeSeconds(at) : null);
                    context.Principal = Principal(session);
                    return;
                }
                context.Principal = Principal((await service.External(token.Issuer, token.Subject)).Id);
            };
            o.Events.OnRemoteFailure = context =>
            {
                var code = (context.Failure as Fault ?? context.Failure?.InnerException as Fault)?.Code ?? "external_failed";
                context.Response.Redirect(context.Properties?.Items.ContainsKey(ConfirmItem) == true ? context.Properties.RedirectUri + "?confirm=failed" : "/login?error=" + code);
                context.HandleResponse();
                return Task.CompletedTask;
            };
        });
    }
}
