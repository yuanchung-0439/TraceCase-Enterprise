using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

public class ExternalTests(Fixture fixture) : ApprovalTest(fixture)
{
    static readonly byte[] Bytes = "供應商評選結果"u8.ToArray();
    readonly Lines lines = new();
    bool enabled = true;
    string address = "https://share.test";

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("External:Enabled", enabled.ToString()).UseSetting("External:BaseUrl", address).UseSetting("External:TrustedProxy", "10.1.0.0/16")
            .UseSetting("Logging:LogLevel:Default", "Information");
        builder.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(lines).AddTransient<IStartupFilter, AddressFilter>());
    }

    /// <summary>Keeps everything the platform writes at its normal settings.</summary>
    sealed class Lines : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<string> All = [];
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> text) => All.Enqueue(text(state, e) + e);
        public void Dispose() { }
    }

    /// <summary>Where the request seems to come from.</summary>
    sealed class AddressFilter : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, (http, go) =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Parse(http.Request.Headers["Test-From"].FirstOrDefault() ?? "203.0.113.9");
                return go(http);
            });
            next(app);
        };
    }

    /// <summary>Somebody without an account. Each has an address of their own unless told otherwise.</summary>
    HttpClient Outside(string? from = null, WebApplicationFactory<Program>? api = null)
    {
        var client = (api ?? Main).CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add("Test-From", from ?? $"198.51.100.{Random.Shared.Next(1, 255)}");
        return client;
    }

    object Terms(int days = 7, int downloads = 5) => new { recipient = "乙公司，林小姐", until = Today.AddDays(days), downloads };

    async Task<string> Address(string who, Guid id) =>
        new Uri((await Json(await (await As(who)).PostAsJsonAsync($"/api/approvals/{id}/link", new { }))).GetProperty("url").GetString()!).AbsolutePath;

    /// <summary>An approved link to an L2 file, and its address.</summary>
    async Task<(Guid Document, Guid Version, Guid Case, string Path)> Shared(Level level = Level.L2, int days = 7, int downloads = 5, string name = "評選結果.txt")
    {
        var (document, version) = await Publish(name, Bytes, level);
        var id = await Ask("member", "External", version, Terms(days, downloads));
        await Ok(Approve("boss", id));
        if (level == Level.L3) await Ok(Approve("admin", id));
        Assert.Equal(ApprovalState.Done, (await Case(id)).State);
        return (document, version, id, await Address("member", id));
    }

    async Task Gone(string path)
    {
        var expected = await Outside().GetAsync("/s/" + new string('A', 43));
        foreach (var response in new[] { await Outside().GetAsync(path), await Outside().PostAsync(path, null) })
        {
            Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (expected.StatusCode, response.StatusCode));
            Assert.Equal(await expected.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData(false, "https://share.test")]
    [InlineData(true, "http://share.test")]
    [InlineData(true, "")]
    public async Task Feature_is_closed_by_default(bool on, string url)
    {
        var (document, version, id, path) = await Shared();
        var (_, open) = await Publish("b.txt", Bytes, Level.L1);
        (enabled, address) = (on, url);
        var closed = Api();
        Assert.Equal(HttpStatusCode.NotFound, (await Outside(api: closed).GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Outside(api: closed).PostAsync(path, null)).StatusCode);
        var member = await SignedIn(closed, "member");
        foreach (var call in new[] { member.PostAsJsonAsync($"/api/approvals/{id}/link", new { }), member.GetAsync($"/api/documents/{document}/links"), member.PostAsJsonAsync($"/api/versions/{open}/links", Terms()) })
            Assert.Equal(HttpStatusCode.NotFound, (await call).StatusCode);
        await Refused(422, "external_off", member.PostAsJsonAsync("/api/approvals", new { kind = "External", versionId = version, reason = "x", terms = Terms() }));
        var actions = (await Get(member, $"/api/documents/{document}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString());
        Assert.DoesNotContain("shareExternal", actions);
    }

    [Fact]
    public async Task Someone_without_an_account_downloads_the_approved_file()
    {
        var (document, _, _, path) = await Shared(Level.L3);
        var page = await Outside().GetAsync(path);
        Assert.Equal((HttpStatusCode.OK, "text/html"), (page.StatusCode, page.Content.Headers.ContentType!.MediaType));
        Assert.Equal(("no-store", "no-referrer"), (page.Headers.CacheControl!.ToString(), page.Headers.GetValues("Referrer-Policy").Single()));
        var file = await Outside().PostAsync(path, null);
        Assert.Equal(Bytes, await file.Content.ReadAsByteArrayAsync());
        Assert.Equal("評選結果.txt", file.Content.Headers.ContentDisposition!.FileNameStar);
        var link = (await Get(await As("clerk"), $"/api/documents/{document}/links"))[0];
        Assert.Equal((1, 5, "乙公司，林小姐"), (link.GetProperty("downloads").GetInt32(), link.GetProperty("maxDownloads").GetInt32(), link.GetProperty("recipient").GetString()));
        await using var db = Db();
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.DocumentId == document && e.Action == "external.start" && e.ActorId == null));
        Assert.Equal("ok", (await db.AuditEvents.SingleAsync(e => e.DocumentId == document && e.Action == "external.end")).Result);
    }

    [Fact]
    public async Task L4_and_L5_can_never_be_shared_outside()
    {
        var (document, version) = await Publish("a.txt", Bytes, Level.L4);
        await Refused(403, "external_forbidden", TryAsk("member", "External", version, Terms()));
        await Refused(403, "external_forbidden", (await As("boss")).PostAsJsonAsync($"/api/versions/{version}/links", Terms()));
        await Sql($"update documents set level = 5 where id = '{document}'");
        await Refused(403, "external_forbidden", TryAsk("member", "External", version, Terms()));
    }

    [Fact]
    public async Task L1_needs_no_approval_and_higher_levels_do()
    {
        var (_, open) = await Publish("a.txt", Bytes, Level.L1);
        await Refused(422, "not_needed", TryAsk("member", "External", open, Terms()));
        await Refused(403, "forbidden", (await As("viewer")).PostAsJsonAsync($"/api/versions/{open}/links", Terms()));
        var url = (await Json(await (await As("member")).PostAsJsonAsync($"/api/versions/{open}/links", Terms()))).GetProperty("url").GetString()!;
        Assert.StartsWith("https://share.test/s/", url);
        Assert.Equal(Bytes, await (await Outside().PostAsync(new Uri(url).AbsolutePath, null)).Content.ReadAsByteArrayAsync());
        var (_, inside) = await Publish("b.txt", Bytes);
        await Refused(403, "approval_required", (await As("member")).PostAsJsonAsync($"/api/versions/{inside}/links", Terms()));
        await Refused(403, "forbidden", TryAsk("viewer", "External", inside, Terms()));
    }

    [Fact]
    public async Task A_controlled_document_leaves_only_in_its_effective_version()
    {
        var (_, version) = await Draft(Notice);
        await Refused(422, "not_effective", TryAsk("member", "External", version, Terms()));
    }

    [Fact]
    public async Task Link_points_to_the_approved_version_even_after_an_update()
    {
        var (document, _, _, path) = await Shared();
        await Publish("評選結果.txt", "newer"u8.ToArray(), documentId: document, baseVersion: 1);
        Assert.Equal(Bytes, await (await Outside().PostAsync(path, null)).Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Raised_level_deleted_document_or_revoked_link_stops_at_once()
    {
        var (document, _, _, path) = await Shared();
        await Sql($"update documents set level = 3 where id = '{document}'"); // Approved as L2 only.
        await Gone(path);
        await Sql($"update documents set level = 2, deleted_at = now() where id = '{document}'");
        await Gone(path);
        await Sql($"update documents set deleted_at = null where id = '{document}'");
        Assert.Equal(HttpStatusCode.OK, (await Outside().GetAsync(path)).StatusCode);
        var link = (await Get(await As("boss"), $"/api/documents/{document}/links"))[0].GetProperty("id").GetGuid();
        await Refused(404, "not_found", (await As("hrboss")).DeleteAsync($"/api/links/{link}"));
        await Ok((await As("clerk")).DeleteAsync($"/api/links/{link}")); // Any editor may stop it.
        await Gone(path);
    }

    [Fact]
    public async Task Unknown_expired_and_revoked_links_look_the_same()
    {
        var (_, _, _, path) = await Shared(days: 1);
        foreach (var wrong in new[] { "/s/x", "/s/" + new string('/', 3), path + "x", path[..^1], "/s/%20%E2%80%AE", "/s/a%2Fb" }) await Gone(wrong);
        Clock.Offset += TimeSpan.FromDays(2);
        await Gone(path);
    }

    [Fact]
    public async Task Link_ends_with_the_chosen_day_in_Taipei()
    {
        var (_, _, _, path) = await Shared(days: 0);
        var midnight = new DateTimeOffset(Today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8));
        Clock.Offset += midnight - Clock.GetUtcNow() - TimeSpan.FromSeconds(30);
        Assert.Equal(HttpStatusCode.OK, (await Outside().GetAsync(path)).StatusCode);
        Clock.Offset += TimeSpan.FromSeconds(31);
        await Gone(path);
    }

    [Fact]
    public async Task Download_limit_holds_under_parallel_requests()
    {
        var (_, _, _, path) = await Shared(downloads: 2);
        await using var db = Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("select 1 from external_links for update");
        var running = Enumerable.Range(0, 5).Select(_ => Outside().PostAsync(path, null)).ToList();
        for (var i = 0; i < 100 && await Blocked() < 5; i++) await Task.Delay(50);
        Assert.Equal(5, await Blocked());
        await tx.CommitAsync();
        Assert.Equal(2, (await Task.WhenAll(running)).Count(r => r.StatusCode == HttpStatusCode.OK));
        await Gone(path);
    }

    [Fact]
    public async Task Page_shows_only_the_file_name_and_size()
    {
        var (document, version, id, path) = await Shared(name: "a<b>&\"c\".txt");
        var html = await (await Outside().GetAsync(path)).Content.ReadAsStringAsync();
        Assert.Contains("a&lt;b&gt;&amp;&quot;c&quot;.txt", html);
        Assert.Contains($"{Bytes.Length} 位元組", html);
        foreach (var secret in new[] { document.ToString(), version.ToString(), id.ToString(), "測試", World.FinanceSpace.Name, "林小姐", "季結對帳", "L2", "a<b>", path[3..] })
            Assert.DoesNotContain(secret, html);
    }

    [Fact]
    public async Task Guessing_is_rate_limited()
    {
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.NotFound, (await Outside("192.0.2.1").GetAsync($"/s/{i}")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Outside("192.0.2.1").GetAsync("/s/x")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Outside("192.0.2.1").PostAsync("/s/x", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Outside("192.0.2.2").GetAsync("/s/x")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Outside("192.0.2.1").GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task Only_a_trusted_proxy_may_say_where_a_request_comes_from()
    {
        async Task<HttpStatusCode> From(string sender, string claimed)
        {
            var client = Outside(sender);
            client.DefaultRequestHeaders.Add("X-Forwarded-For", claimed);
            return (await client.GetAsync("/s/x")).StatusCode;
        }
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.NotFound, await From("192.0.2.7", $"198.51.100.{i}"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await From("192.0.2.7", "198.51.100.99")); // A made-up address does not help.
        for (var i = 0; i < 25; i++) Assert.Equal(HttpStatusCode.NotFound, await From("10.1.2.3", $"203.0.113.{i}"));
    }

    [Fact]
    public async Task Token_never_appears_in_logs_or_audit()
    {
        var (_, _, _, path) = await Shared();
        await Outside().GetAsync(path);
        await Outside().PostAsync(path, null);
        await Outside().GetAsync(path + "x");
        Assert.NotEmpty(lines.All);
        Assert.DoesNotContain(lines.All, l => l.Contains(path[3..]));
        await using var db = Db();
        Assert.Equal(0, (await db.Database.SqlQuery<int>($"""select count(*)::int as "Value" from audit_events e where e::text like {"%" + path[3..] + "%"}""").ToListAsync()).Single());
        Assert.Equal(0, (await db.Database.SqlQuery<int>($"""select count(*)::int as "Value" from external_links e where e::text like {"%" + path[3..] + "%"}""").ToListAsync()).Single());
    }

    [Fact]
    public async Task A_new_address_replaces_the_old_one_and_only_the_requester_gets_it()
    {
        var (_, _, id, path) = await Shared();
        Assert.Contains("link", (await Get(await As("member"), $"/api/approvals/{id}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        await Refused(403, "forbidden", (await As("boss")).PostAsJsonAsync($"/api/approvals/{id}/link", new { }));
        var next = await Address("member", id);
        Assert.NotEqual(path, next);
        await Gone(path);
        Assert.Equal(HttpStatusCode.OK, (await Outside().GetAsync(next)).StatusCode);
    }

    [Theory]
    [InlineData(-1, 5, "乙公司")]
    [InlineData(31, 5, "乙公司")]
    [InlineData(7, 0, "乙公司")]
    [InlineData(7, 101, "乙公司")]
    [InlineData(7, 5, " ")]
    public async Task Terms_are_checked(int days, int downloads, string recipient)
    {
        var (_, version) = await Publish("a.txt", Bytes);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await TryAsk("member", "External", version, new { recipient, until = Today.AddDays(days), downloads })).StatusCode);
    }

    [Fact]
    public async Task Approving_after_the_chosen_day_is_refused()
    {
        var (_, version) = await Publish("a.txt", Bytes);
        var id = await Ask("member", "External", version, Terms(1));
        Clock.Offset += TimeSpan.FromDays(2);
        SignOutAll();
        await Refused(409, "terms_expired", Approve("boss", id));
    }
}
