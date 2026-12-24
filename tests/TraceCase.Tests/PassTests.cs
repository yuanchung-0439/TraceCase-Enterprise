using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

public class PassTests(Fixture fixture) : ApprovalTest(fixture)
{
    static readonly byte[] Bytes = "往來銀行名單"u8.ToArray();

    async Task<HttpResponseMessage> Link(string who, Guid version) => await (await As(who)).PostAsJsonAsync($"/api/versions/{version}/download", new { });

    async Task<string> LinkTo(string who, Guid version) => (await Json(await Link(who, version))).GetProperty("url").GetString()!;

    async Task<Guid> Granted(string who, Guid version, string by = "boss")
    {
        var id = await Ask(who, "Download", version);
        await Ok(Approve(by, id));
        Assert.Equal(ApprovalState.Done, (await Case(id)).State);
        return id;
    }

    /// <summary>Lets someone from another department read it.</summary>
    async Task Share(Guid document, string with = "hr") =>
        await Json(await (await As("boss")).PostAsJsonAsync($"/api/documents/{document}/shares", new { kind = "Person", principalId = Ids[with], role = "Viewer" }));

    [Fact]
    public async Task L4_download_works_once_within_15_minutes_of_approval()
    {
        var (document, version) = await Publish("a.txt", Bytes, Level.L4);
        await Refused(403, "approval_required", Link("member", version));
        await Granted("member", version);
        var offered = (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("versions")[0].GetProperty("downloadUntil");
        Assert.InRange(offered.GetDateTimeOffset() - Clock.GetUtcNow(), TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        Assert.Equal(Bytes, await (await As("member")).GetByteArrayAsync(await LinkTo("member", version)));
        await Refused(403, "approval_required", Link("member", version));
        Assert.Equal(JsonValueKind.Null, (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("versions")[0].GetProperty("downloadUntil").ValueKind);

        await Granted("member", version);
        Clock.Offset += TimeSpan.FromMinutes(16);
        await Refused(403, "approval_required", Link("member", version));
    }

    [Fact]
    public async Task Two_simultaneous_downloads_with_one_pass_send_one_file()
    {
        var (_, version) = await Publish("a.txt", Bytes, Level.L4);
        await Granted("member", version);
        string[] urls = [await LinkTo("member", version), await LinkTo("member", version), await LinkTo("member", version)];
        var member = await As("member");
        // Holds the pass until all three have found it unused, so they really compete.
        await using var db = Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("select 1 from download_passes for update");
        var running = urls.Select(u => member.GetAsync(u)).ToList();
        for (var i = 0; i < 100 && await Blocked() < 3; i++) await Task.Delay(50);
        Assert.Equal(3, await Blocked());
        await tx.CommitAsync();
        var answers = await Task.WhenAll(running);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden], answers.Select(a => a.StatusCode).Order());
    }

    async Task<int> Blocked()
    {
        await using var db = Db();
        return (await db.Database.SqlQuery<int>($"""select count(*)::int as "Value" from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'""").ToListAsync()).Single();
    }

    [Fact]
    public async Task Pass_is_for_one_person_and_one_version()
    {
        var (document, first) = await Publish("a.txt", Bytes, Level.L4);
        var (_, second) = await Publish("a.txt", "v2"u8.ToArray(), Level.L4, documentId: document, baseVersion: 1);
        await Granted("member", first);
        await Refused(403, "approval_required", Link("boss", first));
        await Refused(403, "approval_required", Link("member", second));
        await Ok(Link("member", first));
    }

    [Fact]
    public async Task Losing_access_after_approval_stops_the_download()
    {
        var (first, small) = await Publish("a.txt", Bytes, Level.L4);
        var (second, big) = await Publish("big.bin", RandomNumberGenerator.GetBytes(40 * 1024 * 1024), Level.L4);
        await Share(first);
        await Share(second);
        await Granted("hr", small, "hrboss");
        await Granted("hr", big, "hrboss");
        var url = await LinkTo("hr", small);
        var running = await (await As("hr")).GetAsync(await LinkTo("hr", big), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, running.StatusCode);
        await using var stream = await running.Content.ReadAsStreamAsync();
        await stream.ReadExactlyAsync(new byte[1024]);
        await Sql($"delete from grants where principal_id = '{Ids["hr"]}'");
        await Refused(404, "not_found", (await As("hr")).GetAsync(url));
        await Assert.ThrowsAnyAsync<Exception>(() => stream.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task A_long_transfer_may_outlast_its_pass()
    {
        var bytes = RandomNumberGenerator.GetBytes(40 * 1024 * 1024);
        var (_, version) = await Publish("big.bin", bytes, Level.L4);
        await Granted("member", version);
        var response = await (await As("member")).GetAsync(await LinkTo("member", version), HttpCompletionOption.ResponseHeadersRead);
        Clock.Offset += TimeSpan.FromMinutes(16);
        Assert.Equal(bytes.Length, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task Raising_the_level_to_L5_voids_the_pass()
    {
        var (document, version) = await Publish("a.txt", Bytes, Level.L4);
        await Granted("member", version);
        await Sql($"update documents set level = 5 where id = '{document}'");
        await Refused(403, "l5_not_available", Link("member", version));
        await Refused(403, "l5_not_available", TryAsk("member", "Download", version));
    }

    [Fact]
    public async Task Only_what_needs_an_approval_can_be_asked_for_and_only_once()
    {
        var (_, plain) = await Publish("a.txt", Bytes);
        await Refused(422, "not_needed", TryAsk("member", "Download", plain));
        var (_, secret) = await Publish("b.txt", Bytes, Level.L4);
        var id = await Ask("member", "Download", secret);
        await Refused(409, "already_requested", TryAsk("member", "Download", secret));
        await Ok(Approve("boss", id));
        await Refused(409, "already_requested", TryAsk("member", "Download", secret)); // The pass is still there.
        await Ok(TryAsk("clerk", "Download", secret));
    }

    [Fact]
    public async Task Nothing_is_approved_for_someone_who_lost_access()
    {
        var (document, version) = await Publish("a.txt", Bytes, Level.L4);
        await Share(document);
        var id = await Ask("hr", "Download", version);
        await Sql($"delete from grants where principal_id = '{Ids["hr"]}'");
        await Refused(409, "requester_access", Approve("hrboss", id));
        await Ok(Act("hrboss", id, "return", new { comment = "已離開專案" }));
    }
}
