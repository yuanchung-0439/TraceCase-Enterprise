using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>"member" uploads. "admin" looks after security.</summary>
public class AppealTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly byte[] Bytes = "password: example1234"u8.ToArray();

    async Task<(Guid Document, Guid Version)> Stopped(string reason = "secret", Guid? onto = null)
    {
        var ids = await Upload("操作手冊.txt", Bytes, documentId: onto, baseVersion: onto is null ? null : 1);
        await RunInternal();
        await Done(Engine(Main), (await Claim(Engine(Main), "inspect"))!, Scan(Level.L5, "blocked", reason == "malware" ? "infected" : "clean", reason) with { Fields = new() { ["憑證格式"] = 1 } });
        return ids;
    }

    async Task<HttpResponseMessage> Appeal(Guid version, string who = "member", string note = "這是手冊裡的範例密碼") =>
        await (await As(who)).PostAsJsonAsync($"/api/versions/{version}/appeal", new { note });

    async Task<HttpResponseMessage> Clear(Guid version, bool approve = true, string who = "admin") =>
        await (await As(who)).PostAsJsonAsync($"/api/versions/{version}/clearance", new { approve, note = "已向上傳者確認" });

    static async Task Done(Task<HttpResponseMessage> call) => Assert.Equal(HttpStatusCode.NoContent, (await call).StatusCode);

    async Task CleanUp()
    {
        await using var scope = Main.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<JobRunner>().CleanUp();
    }

    async Task<JsonElement> Seen(Guid document, string who = "member") => (await Get(await As(who), $"/api/documents/{document}")).GetProperty("versions")[0];

    [Theory]
    [InlineData("secret")]
    [InlineData("restricted")]
    public async Task A_second_person_can_release_what_was_blocked_by_mistake(string reason)
    {
        var (document, version) = await Stopped(reason);
        Assert.Equal(JsonValueKind.String, (await Seen(document)).GetProperty("appealUntil").ValueKind);
        await Refused(422, "bad_text", Appeal(version, note: " "));
        await Done(Appeal(version));
        Assert.Equal((Safety.NeedsReview, "appeal", Level.L4), ((await Version(version)).Safety, (await Version(version)).Reason, (await Version(version)).Level));
        var item = Assert.Single((await Get(await As("admin"), "/api/reviews")).EnumerateArray());
        Assert.Equal((reason, "這是手冊裡的範例密碼", 1), (item.GetProperty("blocked").GetString(), item.GetProperty("appeal").GetString(), item.GetProperty("found").GetProperty("憑證格式").GetInt32()));
        await Done(Clear(version));
        await RunInternal();
        var v = await Version(version);
        Assert.Equal((Safety.Available, Level.L4, Ids["admin"], 1), (v.Safety, v.Level, v.ClearedById, v.Document.CurrentVersion));
        Assert.Null(await Claim(Engine(Main))); // No preview, and nothing for search or answers.
        var log = (await Get(await As("boss"), $"/api/documents/{document}/events")).EnumerateArray().Select(e => e.GetProperty("action").GetString());
        Assert.Superset(new HashSet<string?> { "version.appeal", "version.clear" }, log.ToHashSet());
    }

    [Fact]
    public async Task A_refused_appeal_is_final()
    {
        var (_, version) = await Stopped();
        var key = (await Version(version)).ObjectKey!;
        await Done(Appeal(version));
        await Done(Clear(version, approve: false));
        Assert.Equal((Safety.Blocked, "rejected", (string?)null), ((await Version(version)).Safety, (await Version(version)).Reason, (await Version(version)).ObjectKey));
        await Assert.ThrowsAsync<ObjectMissing>(() => Fixture.Objects.Open(Zone.Q, key));
        await Refused(409, "no_appeal", Appeal(version));
    }

    [Theory]
    [InlineData("malware")]
    [InlineData("unreadable")]
    public async Task Other_reasons_allow_none_and_the_file_is_gone(string reason)
    {
        var (document, version) = await Stopped(reason);
        Assert.Null((await Version(version)).ObjectKey);
        Assert.Equal(JsonValueKind.Null, (await Seen(document)).GetProperty("appealUntil").ValueKind);
        await Refused(409, "no_appeal", Appeal(version));
    }

    [Fact]
    public async Task Only_the_uploader_appeals_and_nobody_decides_about_their_own()
    {
        await Sql("update people set duties = 2 where login = 'member'");
        var (_, version) = await Stopped();
        await Refused(404, "not_found", Appeal(version, "clerk"));
        await Refused(404, "not_found", Appeal(version, "admin"));
        await Refused(409, "not_ready", (await As("member")).GetAsync($"/api/versions/{version}/pages/1"));
        await Done(Appeal(version));
        await Refused(403, "self_review", Clear(version, who: "member"));
        await Refused(409, "no_appeal", Appeal(version));
    }

    [Fact]
    public async Task The_file_is_kept_for_seven_days()
    {
        var (_, version) = await Stopped();
        var key = (await Version(version)).ObjectKey!;
        Clock.Offset += TimeSpan.FromDays(6);
        await CleanUp();
        await using (await Fixture.Objects.Open(Zone.Q, key)) { }
        Clock.Offset += TimeSpan.FromDays(1.1);
        SignOutAll();
        await Refused(409, "no_appeal", Appeal(version));
        await CleanUp();
        Assert.Null((await Version(version)).ObjectKey);
        await Assert.ThrowsAsync<ObjectMissing>(() => Fixture.Objects.Open(Zone.Q, key));
    }

    [Fact]
    public async Task An_appeal_that_waits_is_never_cleaned_up()
    {
        var (_, version) = await Stopped();
        await Done(Appeal(version));
        Clock.Offset += TimeSpan.FromDays(30);
        SignOutAll();
        await CleanUp();
        await Done(Clear(version));
        await RunInternal();
        Assert.Equal(Safety.Available, (await Version(version)).Safety);
    }

    [Fact]
    public async Task An_older_file_never_replaces_a_newer_one()
    {
        var (document, _) = await Publish("操作手冊.txt", Bytes);
        var (_, second) = await Stopped(onto: document);
        await Publish("操作手冊.txt", Bytes, documentId: document, baseVersion: 1);
        await Refused(409, "no_appeal", Appeal(second));
        Assert.Equal(3, (await Version(second)).Document.CurrentVersion);
    }

    [Fact]
    public async Task Nobody_starts_from_the_version_before_while_an_appeal_waits()
    {
        var (document, _) = await Publish("操作手冊.txt", Bytes);
        var (_, second) = await Stopped(onto: document);
        await Done(Appeal(second));
        await Refused(409, "version_pending", (await As("clerk")).PostAsync($"/api/documents/{document}/checkout", null));
        await Done(Clear(second));
        await RunInternal();
        Assert.Equal(2, (await Version(second)).Document.CurrentVersion);
    }

    [Fact]
    public async Task An_appeal_waits_for_a_colleague_who_is_changing_the_document()
    {
        var (document, _) = await Publish("操作手冊.txt", Bytes);
        var (_, second) = await Stopped(onto: document);
        Assert.True((await (await As("clerk")).PostAsync($"/api/documents/{document}/checkout", null)).IsSuccessStatusCode);
        await Refused(409, "checked_out", Appeal(second));
    }
}
