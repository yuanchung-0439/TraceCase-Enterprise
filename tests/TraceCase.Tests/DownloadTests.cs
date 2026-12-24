using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;
using TraceCase.Core.Documents;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class DownloadTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly byte[] Bytes = "差旅費 1200"u8.ToArray();

    async Task<HttpResponseMessage> Ask(string who, Guid version, string? purpose = null) =>
        await (await As(who)).PostAsJsonAsync($"/api/versions/{version}/download", new { purpose });

    async Task<HttpResponseMessage> Fetch(string who, HttpResponseMessage asked) =>
        await (await As(who)).GetAsync((await Json(asked)).GetProperty("url").GetString(), HttpCompletionOption.ResponseHeadersRead);

    async Task<List<AuditEvent>> Log(Guid version)
    {
        await using var db = Db();
        return await db.AuditEvents.Where(e => e.VersionId == version && e.Action.StartsWith("download")).OrderBy(e => e.Id).ToListAsync();
    }

    [Theory]
    [InlineData(Level.L1)]
    [InlineData(Level.L2)]
    public async Task L1_and_L2_download_directly(Level level)
    {
        var (_, version) = await Publish("年度 報告; \"final\".txt", Bytes, level);
        var response = await Fetch("viewer", await Ask("viewer", version));
        Assert.Equal(Bytes, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("年度 報告; \"final\".txt", response.Content.Headers.ContentDisposition!.FileNameStar);
        Assert.Equal(("application/octet-stream", "nosniff"), (response.Content.Headers.ContentType!.MediaType, response.Headers.GetValues("X-Content-Type-Options").Single()));
        var log = await Log(version);
        Assert.Equal(["download.start", "download.end"], log.Select(e => e.Action));
        Assert.Equal(("ok", Bytes.Length), (log[1].Result, log[1].Detail!.RootElement.GetProperty("bytes").GetInt32()));
    }

    [Fact]
    public async Task L3_requires_a_purpose()
    {
        var (_, version) = await Publish("a.txt", Bytes, Level.L3);
        await Refused(422, "purpose_required", Ask("viewer", version));
        await Refused(422, "purpose_required", Ask("viewer", version, "  "));
        Assert.Equal(Bytes, await (await Fetch("viewer", await Ask("viewer", version, "供季結對帳"))).Content.ReadAsByteArrayAsync());
        Assert.Equal("供季結對帳", (await Log(version))[0].Detail!.RootElement.GetProperty("purpose").GetString());
    }

    [Fact]
    public async Task L4_is_refused_even_for_the_owner()
    {
        var (_, version) = await Publish("a.txt", Bytes, Level.L4);
        await Refused(403, "approval_required", Ask("member", version, "need it"));
        await Refused(403, "approval_required", Ask("boss", version, "need it"));
    }

    [Fact]
    public async Task Viewers_get_only_the_current_version()
    {
        var (document, first) = await Publish("a.txt", Bytes);
        var (_, second) = await Publish("a.txt", "v2"u8.ToArray(), documentId: document, baseVersion: 1);
        await Refused(404, "not_found", Ask("viewer", first));
        await Json(await Ask("viewer", second));
        await Json(await Ask("member", first));
    }

    [Fact]
    public async Task Older_versions_follow_the_level_the_document_has_now()
    {
        var (document, first) = await Publish("a.txt", Bytes);
        await Publish("a.txt", "v2"u8.ToArray(), Level.L4, documentId: document, baseVersion: 1);
        await Refused(403, "approval_required", Ask("member", first));
    }

    [Fact]
    public async Task A_link_works_only_for_the_same_person_and_for_a_minute()
    {
        var (_, version) = await Publish("a.txt", Bytes);
        var url = (await Json(await Ask("member", version))).GetProperty("url").GetString()!;
        await Refused(404, "not_found", (await As("boss")).GetAsync(url));
        await Refused(404, "not_found", (await As("member")).GetAsync(url + "x"));
        Clock.Offset += TimeSpan.FromMinutes(2);
        await Refused(404, "not_found", (await As("member")).GetAsync(url));
    }

    [Fact]
    public async Task Revoking_access_stops_a_running_transfer()
    {
        var bytes = RandomNumberGenerator.GetBytes(40 * 1024 * 1024);
        var (_, version) = await Publish("big.bin", bytes);
        var response = await Fetch("viewer", await Ask("viewer", version));
        Assert.Equal(bytes.LongLength, response.Content.Headers.ContentLength);
        await using var stream = await response.Content.ReadAsStreamAsync();
        await stream.ReadExactlyAsync(new byte[1024]);
        await Sql($"delete from grants where principal_id = '{Ids["viewer"]}' and role = 1");
        await Assert.ThrowsAnyAsync<Exception>(() => stream.CopyToAsync(Stream.Null));
        AuditEvent? end = null;
        for (var i = 0; i < 50 && end is null; i++) { end = (await Log(version)).SingleOrDefault(e => e.Action == "download.end"); await Task.Delay(100); }
        Assert.Equal("interrupted", end!.Result);
        Assert.InRange(end.Detail!.RootElement.GetProperty("bytes").GetInt64(), 1024, 17 * 1024 * 1024);
    }

    [Fact]
    public async Task A_tampered_object_is_never_sent()
    {
        var (_, version) = await Publish("a.txt", Bytes);
        var stored = await Version(version);
        await Fixture.Objects.Write(Zone.L2, stored.ObjectKey!, new MemoryStream("差旅費 9999"u8.ToArray()));
        var link = await Ask("member", version);
        await Refused(409, "integrity", Fetch("member", link));
        Assert.Equal("integrity", (await Log(version)).Last().Result);
    }
}
