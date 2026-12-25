using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Configuration;
using Testcontainers.PostgreSql;
using TraceCase.Core;
using TraceCase.Core.Directory;
using TraceCase.Core.Storage;

[assembly: AssemblyFixture(typeof(TraceCase.Tests.Fixture))]

namespace TraceCase.Tests;

/// <summary>One PostgreSQL and one object store for the run. Every test gets its own copy of a migrated template.</summary>
public sealed class Fixture : IAsyncLifetime
{
    readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithCommand("-c", "max_connections=500", "-c", "fsync=off", "-c", "full_page_writes=off")
        .Build();

    // Development and tests only: this project no longer publishes a community server.
    readonly IContainer objects = new ContainerBuilder("cgr.dev/chainguard/minio@sha256:e3f3dae77e33e315e56da348d614832c226cd3a8a9600e0b6eb65c083ec5f666")
        .WithCommand("server", "/tmp/data")
        .WithEnvironment("MINIO_ROOT_USER", "tracecase").WithEnvironment("MINIO_ROOT_PASSWORD", "tracecase-test")
        .WithPortBinding(9000, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/minio/health/live")))
        .Build();

    public Dictionary<string, string?> StorageSettings => new()
    {
        ["Storage:Endpoint"] = $"http://{objects.Hostname}:{objects.GetMappedPublicPort(9000)}",
        ["Storage:AccessKey"] = "tracecase", ["Storage:SecretKey"] = "tracecase-test",
    };

    public ObjectStore Objects => field ??= new(new ConfigurationBuilder().AddInMemoryCollection(StorageSettings).Build());

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(postgres.StartAsync(), objects.StartAsync());
        await Objects.CreateBuckets();
        await Admin("create database template_tc");
        await using (var db = Open(Url("template_tc"))) await db.Database.MigrateAsync();
        NpgsqlConnection.ClearAllPools();
    }

    public string Url(string database) => new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
    { Database = database, MaxPoolSize = 12, IncludeErrorDetail = true }.ConnectionString;

    public static TraceDb Open(string url) => new(new DbContextOptionsBuilder<TraceDb>().UseTraceCase(url).Options);

    public async Task Admin(string sql)
    {
        await using var c = new NpgsqlConnection(Url("postgres"));
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await postgres.DisposeAsync();
        await objects.DisposeAsync();
    }
}

/// <summary>Real time plus an offset the test controls.</summary>
public sealed class TestClock : TimeProvider
{
    public TimeSpan Offset { get; set; }
    DateTimeOffset? stopped;
    /// <summary>From here on only Offset moves the time.</summary>
    public void Stop() => stopped = base.GetUtcNow();
    public override DateTimeOffset GetUtcNow() => (stopped ?? base.GetUtcNow()) + Offset;
}

/// <summary>The in-memory server has no ports, so a header stands in for the listener that took the call.</summary>
sealed class PortFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((http, go) =>
        {
            http.Connection.LocalPort = int.Parse(http.Request.Headers["Test-Port"].FirstOrDefault() ?? "8080");
            return go();
        });
        next(app);
    };
}

public abstract class ApiTest(Fixture fixture) : IAsyncLifetime
{
    readonly string name = "t_" + Guid.NewGuid().ToString("n");
    readonly List<WebApplicationFactory<Program>> hosts = [];
    protected const string EngineToken = "engine-token-for-tests";
    protected const string Password = "correct horse battery";
    static readonly string Hash = new PasswordHasher<Person>().HashPassword(null!, Password);
    protected TestClock Clock { get; } = new();
    protected Fixture Fixture => fixture;
    protected virtual string Url => fixture.Url(name);

    public virtual async ValueTask InitializeAsync() => await fixture.Admin($"create database {name} template template_tc");

    /// <summary>A separate API process image over the same database.</summary>
    protected WebApplicationFactory<Program> Api(string? url = null)
    {
        var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Main", url ?? Url);
            foreach (var (key, value) in fixture.StorageSettings) b.UseSetting(key, value);
            b.UseSetting("Logging:LogLevel:Default", "None");
            b.UseSetting("Logging:LogLevel:TraceCase.Api.FaultHandler", "Error");
            b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Clock));
            b.UseSetting("Engine:Token", EngineToken);
            b.UseSetting("Runner:Enabled", "false"); // Tests run background steps themselves, one at a time.
            b.ConfigureTestServices(s => s.AddTransient<IStartupFilter, PortFilter>());
            Configure(b);
        });
        hosts.Add(host);
        return host;
    }

    protected virtual void Configure(IWebHostBuilder builder) { }

    protected TraceDb Db() => Fixture.Open(Url);

    protected async Task Sql(string sql)
    {
        await using var c = new NpgsqlConnection(Url);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c) { CommandTimeout = 300 }.ExecuteNonQueryAsync(); // A busy machine needs minutes to fill a large database.
    }

    protected static HttpClient Browser(WebApplicationFactory<Program> api)
    {
        var client = api.CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-TraceCase", "1");
        return client;
    }

    protected async Task<Person> Person(string login, Duty duties = Duty.None)
    {
        await using var db = Db();
        var person = new Person { Login = login, Name = "測試 " + login, PasswordHash = Hash, Duties = duties };
        db.Add(person);
        await db.SaveChangesAsync();
        return person;
    }

    protected static async Task<HttpClient> SignedIn(WebApplicationFactory<Program> api, string login, string password = Password)
    {
        var client = Browser(api);
        var response = await client.PostAsJsonAsync("/api/auth/login", new { login, password });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    protected static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    protected static async Task<JsonElement> Get(HttpClient client, string path) => await Json(await client.GetAsync(path));

    /// <summary>Asserts a refusal by status and stable code.</summary>
    protected static async Task Refused(int status, string code, Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.Equal((status, code), ((int)response.StatusCode, await Code(response)));
    }

    protected static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object body, uint? revision = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        if (revision is not null) request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        return client.SendAsync(request);
    }

    protected static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    public virtual async ValueTask DisposeAsync()
    {
        foreach (var host in hosts) await host.DisposeAsync();
        await using (var c = new NpgsqlConnection(Url)) NpgsqlConnection.ClearPool(c);
        await fixture.Admin($"drop database if exists {name} with (force)");
        GC.SuppressFinalize(this);
    }
}
