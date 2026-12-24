using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class SigningTests(Fixture fixture) : SigningTest(fixture)
{
    [Fact]
    public async Task Signed_file_passes_pdfsig_and_openssl()
    {
        var (id, _, version) = await Approved();
        Assert.Equal((ApprovalState.Signing, 1, Stage.InReview), await Now(id));
        var seal = await Seal();
        Assert.Equal(("示範股份有限公司", 1, "測試憑證，不具效力"), (seal.Stamp!.Signer, seal.Stamp.Version, seal.Stamp.Notice));
        Assert.Equal("測試 boss", Assert.Single(seal.Stamp.Rows).Person);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Original)), seal.Stamp.SourceSha256);
        await RunInternal();
        Assert.Equal((ApprovalState.Signing, 1, Stage.InReview), await Now(id)); // Nobody has checked it yet.
        var signed = await Verify();
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
        Assert.Equal((true, true), authority.Check(signed));
        Assert.Equal(Final, signed[..Final.Length]);

        var link = await Json(await (await As("member")).PostAsJsonAsync($"/api/versions/{version}/signed", new { }));
        var file = await (await As("member")).GetAsync(link.GetProperty("url").GetString());
        Assert.Equal(signed, await file.Content.ReadAsByteArrayAsync());
        Assert.EndsWith("（已簽章）.pdf", file.Content.Headers.ContentDisposition!.FileNameStar);
        Assert.Equal(1, await Told("member", NoticeKind.Finished));
    }

    [Fact]
    public async Task One_changed_byte_fails_in_both_tools()
    {
        await Approved();
        await Seal();
        await RunInternal();
        var signed = await Verify();
        signed[Encoding.Latin1.GetString(signed).IndexOf("ten thousand", StringComparison.Ordinal)] ^= 1;
        Assert.Equal((false, false), authority.Check(signed));
    }

    [Fact]
    public async Task Key_is_asked_once_and_never_exported()
    {
        await Approved();
        await Seal();
        await RunInternal();
        await Verify();
        Assert.Equal(1, keys.Key.Asked);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("range")]
    [InlineData("filled")]
    [InlineData("outside")]
    [InlineData("brackets")]
    public async Task Tampered_preparation_is_refused(string how)
    {
        var (id, _, _) = await Approved();
        await Seal((pdf, place) =>
        {
            var text = Encoding.Latin1.GetString(pdf);
            switch (how)
            {
                case "start": pdf[20] ^= 1; break;
                // Leaves the last bytes out of the signature, so somebody could change them later.
                case "range":
                    var at = text.LastIndexOf($" {pdf.Length - place.After}]", StringComparison.Ordinal);
                    Encoding.Latin1.GetBytes($" {pdf.Length - place.After - 9}]").CopyTo(pdf, at);
                    break;
                case "filled": pdf[place.Before + 10] = (byte)'1'; break;
                case "outside": place = place with { After = pdf.Length + 10 }; break;
                case "brackets": place = place with { Before = place.Before + 1 }; break;
            }
            return (pdf, place);
        });
        await RunInternal();
        Assert.Equal((ApprovalState.Failed, 1, Stage.InReview), await Now(id));
        Assert.Equal("prepared_changed", await Problem(id));
        Assert.Equal(0, keys.Key.Asked);
        Assert.Equal(1, await Told("admin", NoticeKind.Stuck));
    }

    [Fact]
    public async Task Different_rendition_than_approved_is_refused()
    {
        var (id, _, version) = await Approved();
        await Seal();
        var other = Pdfs.Plain("Limit is ten million!");
        var stored = await Rendition(id);
        await Fixture.Objects.Write((await Version(version)).Zone, stored.Key("rendition.pdf"), new MemoryStream(other));
        await RunInternal();
        Assert.Equal((ApprovalState.Failed, "approved_changed", 0), ((await Case(id)).State, await Problem(id), keys.Key.Asked));
    }

    [Fact]
    public async Task A_replaced_digest_is_noticed_because_decisions_cannot_be_changed()
    {
        var (id, _, version) = await Approved();
        await Seal();
        var other = Pdfs.Plain("Limit is ten million!");
        await Fixture.Objects.Write((await Version(version)).Zone, (await Rendition(id)).Key("rendition.pdf"), new MemoryStream(other));
        await Sql($"update renditions set sha256 = '{Convert.ToHexStringLower(SHA256.HashData(other))}'");
        await RunInternal();
        Assert.Equal((ApprovalState.Failed, "approved_changed", 0), ((await Case(id)).State, await Problem(id), keys.Key.Asked));
    }

    [Fact]
    public async Task Timestamp_outage_keeps_the_case_waiting_then_finishes()
    {
        var (id, _, version) = await Approved();
        await Seal();
        line.Down = true;
        await RunInternal();
        for (var i = 0; i < 36; i++)
        {
            Clock.Offset += TimeSpan.FromMinutes(5);
            await RunInternal();
        }
        Assert.Equal((ApprovalState.Signing, 1, Stage.InReview), await Now(id));
        Assert.Equal("dependency_unavailable", await Problem(id));
        line.Down = false;
        Clock.Offset += TimeSpan.FromMinutes(5);
        await RunInternal();
        await Verify();
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
        Assert.Null(await Problem(id));
        var files = await Fixture.Objects.List((await Version(version)).Zone, $"approvals/{id:n}/");
        Assert.Single(files, f => f.EndsWith("/signed.pdf", StringComparison.Ordinal));
        await using var db = Db();
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Action == "approval.sign"));
    }

    [Theory]
    [InlineData("dependency_unavailable", "平台暫時連不上需要的服務。")]
    [InlineData("check_failed", "簽章沒有通過驗證。")]
    [InlineData("anything_else", "處理時發生錯誤。")]
    [InlineData("這份 PDF 設有密碼。", "這份 PDF 設有密碼。")]
    [InlineData(null, null)]
    public void People_read_a_sentence_instead_of_a_code(string? problem, string? shown) => Assert.Equal(shown, ApprovalProblem.Text(ApprovalState.Failed, problem));

    [Fact]
    public async Task Server_lost_while_signing_is_taken_over()
    {
        var (id, _, _) = await Approved();
        await Seal();
        Job lost;
        await using (var scope = Main.Services.CreateAsyncScope())
            lost = (await scope.ServiceProvider.GetRequiredService<JobQueue>().Claim([JobKind.Sign], TimeSpan.Zero))!;
        await RunInternal();
        Assert.Null(await Claim(Engine(Main), "verify"));
        Clock.Offset += TimeSpan.FromSeconds(130);
        await RunInternal();
        await using (var scope = Main.Services.CreateAsyncScope())
            Assert.Equal("lease_lost", (await Assert.ThrowsAsync<TraceCase.Core.Fault>(() =>
                scope.ServiceProvider.GetRequiredService<SealOutcome>().Signed(lost.Id, lost.Lease!.Value, new([1], authority.Company)))).Code);
        await Verify();
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
    }

    /// <summary>A wrong address or an ended contract does not mend itself, so an administrator has to hear of it.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ApprovalState.Failed)]
    [InlineData(HttpStatusCode.NotFound, ApprovalState.Failed)]
    [InlineData(HttpStatusCode.TooManyRequests, ApprovalState.Signing)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ApprovalState.Signing)]
    public async Task Refusal_by_the_timestamp_service_is_not_an_outage(HttpStatusCode status, ApprovalState expected)
    {
        var (id, _, _) = await Approved();
        await Seal();
        line.Status = status;
        await RunInternal();
        Assert.Equal((expected, expected == ApprovalState.Failed ? "timestamp_refused" : "dependency_unavailable"), ((await Case(id)).State, await Problem(id)));
        Assert.Equal(expected == ApprovalState.Failed ? 1 : 0, await Told("admin", NoticeKind.Stuck));
    }

    [Fact]
    public async Task Timestamp_for_another_digest_is_refused()
    {
        var (id, _, _) = await Approved();
        await Seal();
        // The last SHA-256 value in the question is the digest. The nonce stays right.
        line.Change = query => { query[query.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x04, 0x20]) + 5] ^= 1; return query; };
        await RunInternal();
        Assert.Equal((ApprovalState.Failed, "timestamp_refused"), ((await Case(id)).State, await Problem(id)));
    }

    [Fact]
    public async Task Expired_certificate_stops_signing_and_tells_the_admin()
    {
        var (id, _, _) = await Approved();
        await Seal();
        Clock.Offset += TimeSpan.FromDays(400);
        await RunInternal();
        Assert.Equal((ApprovalState.Failed, "certificate_expired", 0), ((await Case(id)).State, await Problem(id), keys.Key.Asked));
        Assert.Equal(1, await Told("admin", NoticeKind.Stuck));
    }

    [Fact]
    public async Task A_certificate_near_its_end_still_signs_and_warns_once()
    {
        Clock.Offset = TimeSpan.FromDays(340);
        SignOutAll();
        for (var i = 0; i < 2; i++)
        {
            await Approved();
            await Seal();
            await RunInternal();
            await Verify();
        }
        Assert.Equal(1, await Told("admin", NoticeKind.Expiring));
    }

    [Fact]
    public async Task Failed_independent_check_never_becomes_effective()
    {
        var (id, _, version) = await Approved();
        await Seal();
        await RunInternal();
        await Verify(valid: false);
        Assert.Equal((ApprovalState.Failed, 1, Stage.InReview), await Now(id));
        Assert.Equal("check_failed", await Problem(id));
        await Refused(404, "not_found", (await As("member")).PostAsJsonAsync($"/api/versions/{version}/signed", new { }));
    }

    [Fact]
    public async Task Retry_after_a_failure_signs_the_same_approved_file()
    {
        var (id, _, _) = await Approved();
        await Seal();
        await RunInternal();
        await Verify(valid: false);
        await Refused(403, "duty_required", (await As("member")).PostAsJsonAsync($"/api/admin/approvals/{id}/retry", new { }));
        await Ok((await As("admin")).PostAsJsonAsync($"/api/admin/approvals/{id}/retry", new { }));
        await Refused(409, "case_closed", (await As("admin")).PostAsJsonAsync($"/api/admin/approvals/{id}/retry", new { }));
        await Seal();
        await RunInternal();
        Assert.Equal((true, true), authority.Check(await Verify()));
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
        Assert.Null(await Problem(id));
        Assert.Single((await Case(id)).Steps.SelectMany(s => s.Seats).SelectMany(s => s.Decisions));
    }

    [Fact]
    public async Task Original_file_is_unchanged_and_both_digests_are_audited()
    {
        var (id, _, version) = await Approved();
        await Seal();
        await RunInternal();
        var signed = await Verify();
        var v = await Version(version);
        await using (var stored = await Fixture.Objects.Open(v.Zone, v.ObjectKey!)) Assert.Equal(SHA256.HashData(Original), await SHA256.HashDataAsync(stored));
        await using var db = Db();
        var detail = (await db.AuditEvents.SingleAsync(e => e.Action == "approval.sign")).Detail!.RootElement.GetRawText();
        foreach (var bytes in new[] { Original, Final, signed }) Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(bytes)), detail);
        Assert.Contains(authority.Company.Thumbprint, detail);
        Assert.All((await Case(id)).Steps.SelectMany(s => s.Seats).SelectMany(s => s.Decisions), d => Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Final)), d.Sha256));
    }

    [Fact]
    public async Task Nobody_is_asked_before_the_final_pdf_is_ready()
    {
        var (_, version) = await Controlled();
        var id = (await Json(await TrySubmit("member", version))).GetProperty("id").GetGuid();
        Assert.Equal((ApprovalState.Preparing, 0), ((await Case(id)).State, await Told("boss", NoticeKind.YourTurn)));
        await Refused(404, "not_found", (await As("boss")).GetAsync($"/api/approvals/{id}/pages/1"));
        await Render();
        Assert.Equal((ApprovalState.Open, 1), ((await Case(id)).State, await Told("boss", NoticeKind.YourTurn)));
    }

    [Fact]
    public async Task A_file_without_a_pdf_goes_back_with_the_reason()
    {
        var (_, version) = await Controlled();
        var id = (await Json(await TrySubmit("member", version))).GetProperty("id").GetGuid();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "render"))!, new RenderResult(0, 0, null, "這份 PDF 設有密碼。"));
        Assert.Equal((ApprovalState.Returned, 1, Stage.Draft), await Now(id));
        Assert.Equal(("這份 PDF 設有密碼。", 1), (await Problem(id), await Told("member", NoticeKind.Returned)));
    }

    [Fact]
    public async Task A_pdf_that_arrives_after_withdrawing_changes_nothing()
    {
        var (_, version) = await Controlled();
        var id = (await Json(await TrySubmit("member", version))).GetProperty("id").GetGuid();
        await Ok(Act("member", id, "withdraw"));
        await Render();
        Assert.Equal((ApprovalState.Withdrawn, 1, Stage.Draft), await Now(id));
        Assert.Equal(0, await Told("boss", NoticeKind.YourTurn));
    }

    [Theory]
    [InlineData(Level.L2, true)]
    [InlineData(Level.L4, false)]
    public async Task Pages_without_masks_are_for_the_signer_and_every_look_is_recorded(Level level, bool editors)
    {
        var (_, version) = await Controlled(level);
        var id = await Submit("member", version);
        var page = await (await As("boss")).GetAsync($"/api/approvals/{id}/pages/1");
        Assert.Equal((HttpStatusCode.OK, "image/webp", true), (page.StatusCode, page.Content.Headers.ContentType!.MediaType, page.Headers.CacheControl!.NoStore));
        Assert.Equal(Page, await page.Content.ReadAsByteArrayAsync());
        await Refused(404, "not_found", (await As("boss")).GetAsync($"/api/approvals/{id}/pages/2"));
        await Refused(404, "not_found", (await As("hr")).GetAsync($"/api/approvals/{id}/pages/1"));
        Assert.Equal(editors ? 200 : 403, (int)(await (await As("member")).GetAsync($"/api/approvals/{id}/pages/1")).StatusCode);
        await using var db = Db();
        Assert.Equal(editors ? 2 : 1, await db.AuditEvents.CountAsync(e => e.Action == "approval.page" && e.VersionId == version));
        await Ok(Approve("boss", id));
        Assert.Equal(editors ? 200 : 403, (int)(await (await As("boss")).GetAsync($"/api/approvals/{id}/pages/1")).StatusCode);
    }

    [Fact]
    public async Task The_next_version_is_compared_with_the_one_in_force()
    {
        var (_, document, first) = await Approved();
        await Seal();
        await RunInternal();
        await Verify();
        var (_, second) = await Publish((await Version(first)).Document.Name, "second"u8.ToArray(), documentId: document, baseVersion: 1);
        var id = (await Json(await TrySubmit("member", second))).GetProperty("id").GetGuid();
        var engine = Engine(Main);
        var job = (await Claim(engine, "render"))!;
        Assert.Equal(Final, await Fetch(engine, job, job.Previous!.Url));
        await Ok(Put(engine, job, "rendition.pdf", Final));
        await Ok(Put(engine, job, "page-1.webp", Page));
        await Ok(Put(engine, job, "diff.json", """{"changes":[],"truncated":false}"""u8.ToArray()));
        await Done(engine, job, new RenderResult(1, 0, 0, null));
        Assert.False((await Get(await As("boss"), $"/api/approvals/{id}/diff")).GetProperty("truncated").GetBoolean());
        Assert.Equal(1, (await Get(await As("boss"), $"/api/approvals/{id}")).GetProperty("rendition").GetProperty("pages").GetInt32());
    }

    [Fact]
    public async Task The_engine_writes_only_the_files_of_its_own_job()
    {
        var (_, version) = await Controlled();
        await Json(await TrySubmit("member", version));
        var engine = Engine(Main);
        var job = (await Claim(engine, "render"))!;
        foreach (var name in new[] { "prepared.pdf", "signed.pdf", "page-0.webp", "page-101.webp", "page-01.webp", "x" })
            await Refused(422, "bad_output", Put(engine, job, name, Page));
        await Refused(409, "lease_lost", Put(engine, job, "rendition.pdf", Final, Guid.NewGuid()));
        // Promises a page that was never sent.
        await Ok(Put(engine, job, "rendition.pdf", Final));
        await Refused(422, "bad_result", Report(engine, job, "done", new { result = new RenderResult(1, 0, null, null) }));
    }

    [Fact]
    public async Task Without_a_company_certificate_nothing_is_submitted()
    {
        var (_, version) = await Controlled();
        await using var bare = Api().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(new SignatureKeys(null))));
        var client = await SignedIn(bare, "member");
        await Refused(422, "signing_off", client.PostAsJsonAsync("/api/approvals", new { kind = "Publish", versionId = version, reason = "年度修訂" }));
    }
}
