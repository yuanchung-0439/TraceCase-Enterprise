using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace TraceCase.Tests;

public class ConfirmTests(Fixture fixture) : ApprovalTest(fixture)
{
    [Theory]
    [InlineData(299, 204, null)]
    [InlineData(300, 403, "confirm_required")]
    public async Task Approving_needs_a_confirmation_within_5_minutes(int seconds, int status, string? code)
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Refused(403, "confirm_required", Act("boss", id, "approve")); // Having signed in is not enough.
        // Stops the clock, so the test's own run time cannot cross the line.
        Clock.Stop();
        await Confirm("boss");
        Clock.Offset += TimeSpan.FromSeconds(seconds);
        var response = await Act("boss", id, "approve");
        Assert.Equal((status, code), ((int)response.StatusCode, status == 204 ? null : await Code(response)));
    }

    [Fact]
    public async Task Confirmation_belongs_to_one_session()
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Confirm("boss");
        var other = await SignedIn(Main, "boss");
        await Refused(403, "confirm_required", other.PostAsJsonAsync($"/api/approvals/{id}/approve", new { }));
        await Ok(Act("boss", id, "approve"));
    }

    [Fact]
    public async Task Wrong_confirmation_counts_toward_the_lockout()
    {
        var boss = await As("boss");
        for (var i = 0; i < 5; i++) await Refused(403, "bad_credentials", boss.PostAsJsonAsync("/api/auth/confirm", new { password = "wrong password" }));
        await Refused(429, "account_locked", boss.PostAsJsonAsync("/api/auth/confirm", new { password = Password }));
        await Refused(429, "account_locked", Browser(Main).PostAsJsonAsync("/api/auth/login", new { login = "boss", password = Password }));
    }

    // A stand-in for the company's identity provider, signing real tokens.
    static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test" };
    string subject = "boss-1", nonce = "";
    TimeSpan age = TimeSpan.Zero;
    bool sendsAuthTime = true;

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("PublicUrl", "https://docs.company.test");
        foreach (var (key, value) in new[] { ("Authority", "https://idp.test"), ("ClientId", "tracecase"), ("ClientSecret", "secret-for-tests") }) builder.UseSetting("Oidc:" + key, value);
        builder.ConfigureTestServices(s => s.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
        {
            var idp = new OpenIdConnectConfiguration { Issuer = "https://idp.test", AuthorizationEndpoint = "https://idp.test/authorize", TokenEndpoint = "https://idp.test/token" };
            idp.SigningKeys.Add(Key);
            o.ConfigurationManager = new Microsoft.IdentityModel.Protocols.StaticConfigurationManager<OpenIdConnectConfiguration>(idp);
            o.TokenValidationParameters.ValidIssuer = "https://idp.test";
            o.TokenValidationParameters.IssuerSigningKey = Key;
            o.Backchannel = new(new Idp(this));
        }));
    }

    sealed class Idp(ConfirmTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            // The provider compares this with the address from the first step.
            Assert.Contains("redirect_uri=https%3A%2F%2Fdocs.company.test%2Fsignin-oidc", request.Content!.ReadAsStringAsync(stop).Result);
            var now = DateTimeOffset.UtcNow;
            List<Claim> claims = [new("sub", test.subject), new("nonce", test.nonce)];
            if (test.sendsAuthTime) claims.Add(new("auth_time", (now - test.age).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64));
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            { Issuer = "https://idp.test", Audience = "tracecase", Subject = new(claims), Expires = now.AddMinutes(5).UtcDateTime, SigningCredentials = new(Key, SecurityAlgorithms.RsaSha256) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent($$"""{"access_token":"x","token_type":"Bearer","id_token":"{{token}}"}""", Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("/api/auth/external")]
    [InlineData("/api/auth/external/confirm?to=/approvals")]
    public async Task The_provider_sends_people_back_to_the_public_address(string start)
    {
        // Behind an HTTPS entrance the request itself arrives as http, and anybody can write any Host.
        var client = await As("boss");
        using var request = new HttpRequestMessage(HttpMethod.Get, start) { Headers = { Host = "evil.test" } };
        var away = HttpUtility.ParseQueryString((await client.SendAsync(request)).Headers.Location!.Query);
        Assert.Equal("https://docs.company.test/signin-oidc", away["redirect_uri"]);
    }

    /// <summary>Follows the browser to the provider and back. Returns where the platform sends it in the end.</summary>
    async Task<string> RoundTrip(HttpClient client, string start)
    {
        var away = (await client.GetAsync(start)).Headers.Location!;
        var query = HttpUtility.ParseQueryString(away.Query);
        if (start.Contains("confirm")) Assert.Equal(("login", "0"), (query["prompt"], query["max_age"]));
        nonce = query["nonce"]!;
        var back = await client.GetAsync($"/signin-oidc?code=abc&state={Uri.EscapeDataString(query["state"]!)}");
        return back.Headers.Location!.ToString();
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("other person", false)]
    [InlineData("old sign-in", false)]
    [InlineData("no time", false)]
    public async Task External_confirmation_needs_the_same_person_and_a_fresh_sign_in(string how, bool accepted)
    {
        var id = await Submit("member", (await Draft(Notice)).Version);
        await Sql($"update people set issuer = 'https://idp.test', subject = login || '-1'");
        var boss = Browser(Main);
        Assert.Equal("/", await RoundTrip(boss, "/api/auth/external"));
        await Refused(403, "confirm_required", boss.PostAsJsonAsync($"/api/approvals/{id}/approve", new { }));

        (subject, age, sendsAuthTime) = how switch
        {
            "other person" => ("hr-1", TimeSpan.Zero, true),
            "old sign-in" => ("boss-1", TimeSpan.FromMinutes(10), true),
            "no time" => ("boss-1", TimeSpan.Zero, false),
            _ => ("boss-1", TimeSpan.Zero, true),
        };
        var end = await RoundTrip(boss, $"/api/auth/external/confirm?to=/approvals/{id}");
        Assert.Equal($"/approvals/{id}" + (accepted ? "" : "?confirm=failed"), end);
        // Still the same person either way, never the one the provider named.
        Assert.Equal("boss", (await Get(boss, "/api/me")).GetProperty("login").GetString());
        var response = await boss.PostAsJsonAsync($"/api/approvals/{id}/approve", new { });
        Assert.Equal(accepted ? 204 : 403, (int)response.StatusCode);
    }

    [Theory]
    [InlineData("https://evil.test/")]
    [InlineData("//evil.test/")]
    [InlineData("/\\evil.test/")]
    public async Task Confirmation_never_leads_to_another_site(string to) =>
        await Refused(422, "bad_return", (await As("boss")).GetAsync("/api/auth/external/confirm?to=" + Uri.EscapeDataString(to)));
}
