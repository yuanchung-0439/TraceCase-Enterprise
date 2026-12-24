using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TraceCase.Core;

[assembly: AssemblyFixture(typeof(TraceCase.Tests.Fixture))]

namespace TraceCase.Tests;

/// <summary>One PostgreSQL container for the run. Every test gets its own copy of a migrated template.</summary>
public sealed class Fixture : IAsyncLifetime
{
    readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithCommand("-c", "max_connections=500", "-c", "fsync=off", "-c", "full_page_writes=off")
        .Build();

    public async ValueTask InitializeAsync()
    {
        await postgres.StartAsync();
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

    public ValueTask DisposeAsync() => postgres.DisposeAsync();
}

public abstract class ApiTest(Fixture fixture) : IAsyncLifetime
{
    readonly string name = "t_" + Guid.NewGuid().ToString("n");
    readonly List<WebApplicationFactory<Program>> hosts = [];
    protected Fixture Fixture => fixture;
    protected string Url => fixture.Url(name);

    public virtual async ValueTask InitializeAsync() => await fixture.Admin($"create database {name} template template_tc");

    /// <summary>A separate API process image over the same database.</summary>
    protected WebApplicationFactory<Program> Api(string? url = null)
    {
        var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Main", url ?? Url);
            b.UseSetting("Logging:LogLevel:Default", "None");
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
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    protected static HttpClient Browser(WebApplicationFactory<Program> api)
    {
        var client = api.CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-TraceCase", "1");
        return client;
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
