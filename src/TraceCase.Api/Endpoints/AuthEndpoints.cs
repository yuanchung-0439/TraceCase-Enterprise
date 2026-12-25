using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Directory;

namespace TraceCase.Api.Endpoints;

public sealed record LoginInput(string Login, string Password);
public sealed record PasswordInput(string Current, string Next);
public sealed record ConfirmInput(string Password);
public sealed record SignInOptions(bool External);
public sealed record PositionView(Guid DepartmentId, string DepartmentName, PositionKind Kind, bool IsManager, DateOnly From, DateOnly? To);
public sealed record MeView(Guid Id, string Login, string Name, IReadOnlyList<Duty> Duties, bool PasswordTemporary, IReadOnlyList<PositionView> Positions, bool External, string? Email, MailMode MailMode, string TimeZone);

static class AuthEndpoints
{
    public static readonly PathString PasswordPath = "/api/auth/password", LogoutPath = "/api/auth/logout", MePath = "/api/me";

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/options", (IConfiguration config) => new SignInOptions(!string.IsNullOrEmpty(config["Oidc:Authority"]))).AllowAnonymous();
        app.MapPost("/api/auth/login", async (LoginInput input, SignIn signIn, TraceDb db, OrganizationCalendar calendar, HttpContext http) =>
        {
            var session = await signIn.Password(input.Login, input.Password);
            await Access.SignIn(http, session);
            return await Me(db, calendar, session.PersonId);
        }).AllowAnonymous();
        app.MapGet("/api/auth/external", (IConfiguration config) => string.IsNullOrEmpty(config["Oidc:Authority"])
            ? throw new Fault("not_found", "尚未設定公司單一登入。", 404)
            : Results.Challenge(new() { RedirectUri = "/" }, [OpenIdConnectDefaults.AuthenticationScheme])).AllowAnonymous();
        app.MapPost(LogoutPath, async (SignIn signIn, HttpContext http) =>
        {
            await signIn.End(http.Actor());
            await http.SignOutAsync();
            return Results.NoContent();
        });
        app.MapPost("/api/auth/confirm", async (ConfirmInput input, SignIn signIn, HttpContext http) =>
        {
            await signIn.Confirm(http.Actor(), input.Password);
            return Results.NoContent();
        });
        app.MapGet("/api/auth/external/confirm", (string to, IConfiguration config, HttpContext http) =>
        {
            if (string.IsNullOrEmpty(config["Oidc:Authority"])) throw new Fault("not_found", "尚未設定公司單一登入。", 404);
            // Only a path on this site. Browsers read "//host" and "/\host" as another site.
            if (to is not ['/', ..] || to is ['/', '/' or '\\', ..] || to.Any(char.IsControl) || to.Contains('?')) throw new Fault("bad_return", "返回位置不正確。", 422);
            return Results.Challenge(Access.Confirmation(http.Actor(), to), [OpenIdConnectDefaults.AuthenticationScheme]);
        });
        app.MapPost(PasswordPath, async (PasswordInput input, SignIn signIn, HttpContext http) =>
        {
            await signIn.ChangePassword(http.Actor(), input.Current, input.Next);
            return Results.NoContent();
        });
        app.MapGet(MePath, (TraceDb db, OrganizationCalendar calendar, HttpContext http) => Me(db, calendar, http.PersonId()));
    }

    static async Task<MeView> Me(TraceDb db, OrganizationCalendar calendar, Guid id)
    {
        var person = await db.People.AsNoTracking().Include(p => p.Positions).ThenInclude(p => p.Department).SingleAsync(p => p.Id == id);
        return new(person.Id, person.Login, person.Name, Split(person.Duties), person.PasswordTemporary, Positions(person), person.PasswordHash is null, person.Email, person.MailMode, calendar.Zone);
    }

    public static IReadOnlyList<Duty> Split(Duty duties) =>
        [.. Enum.GetValues<Duty>().Where(d => d != Duty.None && duties.HasFlag(d))];

    public static IReadOnlyList<PositionView> Positions(Person person) =>
        [.. person.Positions.OrderBy(p => p.Kind).ThenBy(p => p.From)
            .Select(p => new PositionView(p.DepartmentId, p.Department.Name, p.Kind, p.IsManager, p.From, p.To))];
}
