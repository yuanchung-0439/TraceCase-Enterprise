using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core;
using TraceCase.Core.Directory;

namespace TraceCase.Tests;

public class SignInTests(Fixture fixture) : ApiTest(fixture)
{
    /// <summary>Sends A's cookie to another API, as a load balancer would.</summary>
    static async Task<(HttpClient Client, string Cookie)> Login(WebApplicationFactory<Program> api, string login, string password = Password)
    {
        var client = api.CreateClient(new() { BaseAddress = new("https://localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-TraceCase", "1");
        var response = await client.PostAsJsonAsync("/api/auth/login", new { login, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var set = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", set);
        Assert.Contains("secure", set);
        Assert.Contains("samesite=lax", set);
        return (client, set.Split(';')[0]);
    }

    static async Task<HttpStatusCode> Me(WebApplicationFactory<Program> api, string cookie)
    {
        var client = api.CreateClient(new() { BaseAddress = new("https://localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return (await client.GetAsync("/api/me")).StatusCode;
    }

    [Fact]
    public async Task A_session_works_and_ends_on_every_api()
    {
        await Person("lin");
        var (a, b) = (Api(), Api());
        var (client, cookie) = await Login(a, "LIN ");
        Assert.Equal(HttpStatusCode.OK, await Me(b, cookie));

        client.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(b, cookie));
    }

    [Fact]
    public async Task A_disabled_person_loses_access_on_the_next_request()
    {
        await Person("lin");
        var client = await SignedIn(Api(), "lin");
        await Get(client, "/api/me");
        await Sql("update people set active = false");
        await Refused(401, "signed_out", client.GetAsync("/api/me"));
        await Refused(401, "bad_credentials", client.PostAsJsonAsync("/api/auth/login", new { login = "lin", password = Password }));
    }

    [Fact]
    public async Task Sessions_end_when_idle_and_after_eight_hours()
    {
        await Person("lin");
        var api = Api();
        var idle = await SignedIn(api, "lin");
        Clock.Offset += TimeSpan.FromMinutes(31);
        await Refused(401, "signed_out", idle.GetAsync("/api/me"));

        var busy = await SignedIn(api, "lin");
        for (var i = 0; i < 19; i++)
        {
            Clock.Offset += TimeSpan.FromMinutes(25);
            Assert.Equal(HttpStatusCode.OK, (await busy.GetAsync("/api/me")).StatusCode);
        }
        Clock.Offset += TimeSpan.FromMinutes(6);
        await Refused(401, "signed_out", busy.GetAsync("/api/me"));
    }

    [Fact]
    public async Task Changing_the_password_ends_every_other_session()
    {
        await Person("lin");
        var api = Api();
        var (mine, other) = (await SignedIn(api, "lin"), await SignedIn(api, "lin"));
        await Refused(422, "weak_password", mine.PostAsJsonAsync("/api/auth/password", new { current = Password, next = "short" }));
        await Refused(403, "bad_credentials", mine.PostAsJsonAsync("/api/auth/password", new { current = "wrong password", next = "another long password" }));
        var changed = await mine.PostAsJsonAsync("/api/auth/password", new { current = Password, next = "another long password" });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await mine.GetAsync("/api/me")).StatusCode);
        await Refused(401, "signed_out", other.GetAsync("/api/me"));
        await SignedIn(api, "lin", "another long password");
        await using var db = Db();
        var details = (await db.AuditEvents.ToListAsync()).Select(e => e.Detail?.RootElement.ToString() ?? "").ToList();
        Assert.All([Password, "another long password", "wrong password"], secret => Assert.DoesNotContain(details, d => d.Contains(secret)));
    }

    [Fact]
    public async Task A_temporary_password_must_be_replaced_first()
    {
        await Person("lin");
        await Sql("update people set password_temporary = true");
        var client = await SignedIn(Api(), "lin");
        Assert.True((await Get(client, "/api/me")).GetProperty("passwordTemporary").GetBoolean());
        await Refused(403, "password_change_required", client.GetAsync("/api/admin/departments"));
        await client.PostAsJsonAsync("/api/auth/password", new { current = Password, next = "another long password" });
        Assert.False((await Get(client, "/api/me")).GetProperty("passwordTemporary").GetBoolean());
    }

    [Theory]
    [InlineData("lin")]
    [InlineData("nobody")] // Unknown accounts must behave the same, or the lock reveals who exists.
    public async Task Five_wrong_passwords_lock_for_15_minutes(string login)
    {
        await Person("lin");
        var client = Browser(Api());
        var bodies = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var response = await client.PostAsJsonAsync("/api/auth/login", new { login, password = "wrong password" });
            Assert.Equal((401, "bad_credentials"), ((int)response.StatusCode, await Code(response)));
        }
        await Refused(429, "account_locked", client.PostAsJsonAsync("/api/auth/login", new { login, password = Password }));

        Clock.Offset += TimeSpan.FromMinutes(15);
        var after = await client.PostAsJsonAsync("/api/auth/login", new { login, password = Password });
        Assert.Equal(login == "lin" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Parallel_guesses_cannot_pass_the_limit()
    {
        await Person("lin");
        var client = Browser(Api());
        var codes = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
            (int)(await client.PostAsJsonAsync("/api/auth/login", new { login = "lin", password = "wrong password" })).StatusCode));
        Assert.Equal(5, codes.Count(c => c == 401));
        Assert.Equal(15, codes.Count(c => c == 429));
    }

    [Fact]
    public async Task An_external_identity_must_be_registered()
    {
        var person = await Person("lin");
        await Sql("update people set issuer = 'https://idp.test', subject = 'abc'");
        await using var scope = Api().Services.CreateAsyncScope();
        var signIn = scope.ServiceProvider.GetRequiredService<SignIn>();
        Assert.Equal(person.Id, (await signIn.External("https://idp.test", "abc")).PersonId);
        var fault = await Assert.ThrowsAsync<Fault>(() => signIn.External("https://other.test", "abc"));
        Assert.Equal((403, "not_registered"), (fault.Status, fault.Code));
        await using var db = Db();
        Assert.Equal(1, await db.People.CountAsync());
    }
}
