using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TraceCase.Core.Audit;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;
using TraceCase.Core.Security;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class AuditChainTests(Fixture fixture) : SigningTest(fixture)
{
    readonly string bucket = "audit-" + Guid.NewGuid().ToString("n");
    readonly FakeSiem siem = new();

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("Storage:Audit:Bucket", bucket).UseSetting("Siem:Url", "http://siem.test/events");
        builder.ConfigureTestServices(s => s.AddHttpClient<AuditExport>().ConfigurePrimaryHttpMessageHandler(() => siem));
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Use<ObjectStore, int>(async s => { await s.CreateBuckets(); return 0; });
    }

    async Task<T> Use<TService, T>(Func<TService, Task<T>> work, WebApplicationFactory<Program>? host = null) where TService : notnull
    {
        await using var scope = (host ?? Main).Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    Task<int> Extend(WebApplicationFactory<Program>? host = null) => Use<AuditChain, int>(c => c.Extend(), host);
    Task<AuditCheck> Verify() => Use<AuditChain, AuditCheck>(c => c.Verify());
    Task<bool> Summarise(WebApplicationFactory<Program>? host = null) => Use<AuditChain, bool>(c => c.Seal(), host);

    async Task Events(int count, string action = "test.event", DateTimeOffset? at = null)
    {
        await using var db = Db();
        for (var i = 0; i < count; i++)
        {
            db.AuditEvents.Add(new() { At = at ?? Clock.GetUtcNow(), RequestId = "r" + i, ActorId = Ids["member"], Action = action, Result = "ok", Detail = JsonSerializer.SerializeToDocument(new { 說明 = "第 " + i, b = 1.50m }) });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>Someone with full rights over the database.</summary>
    Task Tamper(string sql) => Sql($"alter table audit_events disable trigger user; alter table audit_links disable trigger user; {sql}; alter table audit_events enable trigger user; alter table audit_links enable trigger user");

    [Theory]
    [InlineData("update audit_events set result = 'refused' where id = (select event_id from audit_links where position = 5)", "內容已被修改")]
    [InlineData("update audit_events set detail = detail || '{\"b\": 2}' where id = (select event_id from audit_links where position = 5)", "內容已被修改")]
    [InlineData("update audit_events set at = at + interval '1 microsecond' where id = (select event_id from audit_links where position = 5)", "內容已被修改")]
    [InlineData("delete from audit_events where id = (select event_id from audit_links where position = 5)", "已被刪除")]
    [InlineData("delete from audit_links where position = 5", "第 5 筆")]
    [InlineData("insert into audit_events (at, request_id, policy_revision, action, result) values (now() - interval '3 hours', 'x', 0, 'document.read', 'ok')", "事後插入")]
    public async Task Changing_deleting_or_inserting_an_event_is_found(string sql, string expected)
    {
        await Events(12);
        await Extend();
        var before = await Verify();
        Assert.True(before.Ok, string.Join(" ", before.Problems));
        Assert.True(before.Position >= 12);
        await Tamper(sql);
        await Extend();
        var after = await Verify();
        Assert.False(after.Ok);
        Assert.Contains(after.Problems, p => p.Contains(expected));
        // No summary that says all is well. Security and audit staff hear of it once.
        Assert.False(await Summarise());
        Assert.False(await Summarise());
        await using var db = Db();
        Assert.Equal(0, await db.AuditSeals.CountAsync());
        Assert.Equal(CaseKind.AuditChain, (await db.SecurityCases.SingleAsync()).Kind);
        Assert.Equal(1, await db.Notices.CountAsync(n => n.Kind == NoticeKind.CaseOpened && n.PersonId == Ids["admin"]));
    }

    [Fact]
    public async Task Cutting_the_end_is_found_by_the_sealed_summary()
    {
        await Events(30);
        Assert.True(await Summarise());
        Assert.False(await Summarise()); // One a day.
        // Someone removes the last events and every trace of them in the database, then life goes on.
        await Sql("alter table audit_seals disable trigger user");
        await Tamper("delete from audit_links where position > 7; delete from audit_events where id > (select max(event_id) from audit_links); delete from audit_seals");
        Assert.Contains((await Verify()).Problems, p => p.Contains("只剩"));
        await Events(80);
        await Extend();
        Assert.Contains((await Verify()).Problems, p => p.Contains("不符"));

        // Two people looked into it and closed the case. Summaries go on and name what was found.
        Assert.False(await Summarise());
        await using (var db = Db())
        {
            var found = await db.SecurityCases.SingleAsync();
            (found.State, found.ClosedAt) = (CaseState.Closed, Clock.GetUtcNow());
            await db.SaveChangesAsync();
        }
        Clock.Offset += TimeSpan.FromDays(1);
        Assert.True(await Summarise());
    }

    [Fact]
    public async Task Audit_staff_see_when_the_log_was_last_checked_and_what_did_not_match()
    {
        var admin = await SignedIn(Main, "admin");
        var none = await Get(admin, "/api/audit/chain");
        Assert.Equal(JsonValueKind.Null, none.GetProperty("at").ValueKind);
        await Events(3);
        Assert.True(await Summarise());
        var fine = await Get(admin, "/api/audit/chain");
        Assert.True(fine.GetProperty("position").GetInt64() >= 3);
        Assert.True(fine.GetProperty("signed").GetBoolean());
        Assert.Equal(2555, fine.GetProperty("lockDays").GetInt32());
        Assert.Equal(JsonValueKind.Null, fine.GetProperty("caseId").ValueKind);

        await Tamper("delete from audit_events where id = (select event_id from audit_links where position = 2)");
        Clock.Offset += TimeSpan.FromDays(1);
        admin = await SignedIn(Main, "admin");
        Assert.False(await Summarise());
        var broken = await Get(admin, "/api/audit/chain");
        Assert.Equal(1, broken.GetProperty("problems").GetInt32());
        await using var db = Db();
        Assert.Equal((await db.SecurityCases.SingleAsync()).Id, broken.GetProperty("caseId").GetGuid());
        await Refused(403, "duty_required", (await SignedIn(Main, "member")).GetAsync("/api/audit/chain"));
    }

    [Fact]
    public async Task An_event_that_commits_late_is_still_linked()
    {
        await using var slow = new NpgsqlConnection(Url);
        await slow.OpenAsync();
        await using var tx = await slow.BeginTransactionAsync();
        await new NpgsqlCommand("insert into audit_events (at, request_id, policy_revision, action, result) values (now(), 'slow', 0, 'late', 'ok')", slow, tx).ExecuteNonQueryAsync();
        await Events(5);
        await Extend();
        await tx.CommitAsync();
        await Events(1);
        await Extend();
        var check = await Verify();
        Assert.True(check.Ok, string.Join(" ", check.Problems));
        await using var db = Db();
        Assert.Equal(await db.AuditEvents.CountAsync(), await db.AuditLinks.CountAsync());
        var late = await db.AuditEvents.Where(e => e.Action == "late").Select(e => e.Id).SingleAsync();
        Assert.True(await db.AuditLinks.AnyAsync(l => l.EventId > late && l.Position < db.AuditLinks.Single(x => x.EventId == late).Position));
    }

    [Fact]
    public async Task Two_servers_make_one_chain()
    {
        var second = Api();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async i => { await Events(20); await Extend(i % 2 == 0 ? Main : second); }));
        await Extend();
        var check = await Verify();
        Assert.True(check.Ok, string.Join(" ", check.Problems));
        var made = await Task.WhenAll(Summarise(), Summarise(second), Summarise());
        Assert.Single(made, m => m);
    }

    [Fact]
    public async Task A_sealed_summary_cannot_be_deleted()
    {
        await Events(3);
        Assert.True(await Summarise());
        await using var db = Db();
        var seal = await db.AuditSeals.SingleAsync();
        Assert.NotNull(seal.SignedAt);
        var s3 = new AmazonS3Client(Fixture.StorageSettings["Storage:AccessKey"], Fixture.StorageSettings["Storage:SecretKey"], new AmazonS3Config { ServiceURL = Fixture.StorageSettings["Storage:Endpoint"], ForcePathStyle = true });
        var version = Assert.Single((await s3.ListVersionsAsync(bucket)).Versions);
        await Assert.ThrowsAsync<AmazonS3Exception>(() => s3.DeleteObjectAsync(new() { BucketName = bucket, Key = version.Key, VersionId = version.VersionId, BypassGovernanceRetention = true }));
        // A newer object of the same name does not replace it either.
        await s3.PutObjectAsync(new() { BucketName = bucket, Key = version.Key, ContentBody = "{}" });
        Assert.True((await Verify()).Ok);

        using var file = JsonDocument.Parse((await s3.GetObjectAsync(bucket, version.Key, version.VersionId)).ResponseStream);
        var summary = file.RootElement.GetProperty("summary").GetString()!;
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(summary)), detached: true);
        cms.Decode(file.RootElement.GetProperty("signature").GetBytesFromBase64());
        cms.CheckSignature(verifySignatureOnly: true);
        Assert.Contains($"\"position\":{seal.Position}", summary);
        await Assert.ThrowsAsync<PostgresException>(() => Sql("delete from audit_seals"));
        await Assert.ThrowsAsync<PostgresException>(() => Sql("update audit_links set position = position + 100"));
    }

    [Fact]
    public async Task Export_repeats_but_never_skips()
    {
        await Events(1200);
        await Extend();
        siem.Fail = n => n is 1 or 3; // Refused once, and once it was stored but the answer was lost.
        for (var i = 0; i < 4; i++)
            try { await Use<AuditExport, int>(e => e.Push()); } catch (HttpRequestException) { }
        await using var db = Db();
        var positions = siem.Lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("position").GetInt64()).ToList();
        Assert.Equal(await db.AuditLinks.CountAsync(), positions.Distinct().Count());
        Assert.True(positions.Count > positions.Distinct().Count());
        Assert.Equal(positions.Distinct().Order(), positions.Distinct());
        Assert.Equal("第 0", JsonDocument.Parse(siem.Lines.First(l => l.Contains("test.event"))).RootElement.GetProperty("detail").GetProperty("說明").GetString());
    }
}

/// <summary>Stores what it gets even when it answers with an error.</summary>
sealed class FakeSiem : HttpMessageHandler
{
    int calls;
    public Func<int, bool> Fail = _ => false;
    public readonly ConcurrentQueue<string> Received = [];
    public IEnumerable<string> Lines => Received;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
    {
        Assert.Equal("http://siem.test/events", request.RequestUri!.ToString());
        var body = await request.Content!.ReadAsStringAsync(stop);
        var fail = Fail(Interlocked.Increment(ref calls));
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Received.Enqueue(line);
        return new(fail ? HttpStatusCode.BadGateway : HttpStatusCode.OK);
    }
}
