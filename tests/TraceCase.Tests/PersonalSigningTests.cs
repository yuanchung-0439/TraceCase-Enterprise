using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>
/// People sign the approved PDF with their own card, outside the platform, and send it back. The engine is played by
/// the test, so these are about who may do what and what each finding means.
/// </summary>
public class PersonalSigningTests(Fixture fixture) : SigningTest(fixture)
{
    readonly Dictionary<string, X509Certificate2> cards = [];

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("Signing:PersonalRootsPath", authority.Roots);
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        await db.DocumentTypes.Where(t => t.Id == Notice.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.Signature, SignatureLevel.S3));
        foreach (var who in new[] { "boss", "clerk" })
        {
            cards[who] = authority.Card("測試 " + who);
            await Ok(Register(who, cards[who]));
        }
    }

    async Task<HttpResponseMessage> Register(string who, X509Certificate2 card, string by = "admin") =>
        await (await As(by)).PutAsync($"/api/admin/people/{Ids[who]}/certificate", new ByteArrayContent(Encoding.ASCII.GetBytes(card.ExportCertificatePem())));

    /// <summary>Everybody has approved. The named people sign next, in this order.</summary>
    async Task<(Guid Case, Guid Document, Guid Version)> Waiting(params string[] signers)
    {
        var (document, version) = await Controlled();
        var id = await Submit("member", version, terms: new { signers = signers.Select(s => Ids[s]) });
        await Ok(Approve("boss", id));
        return (id, document, version);
    }

    async Task<HttpResponseMessage> TryFile(string who, Guid id) => await (await As(who)).GetAsync($"/api/approvals/{id}/signing-file");
    async Task<byte[]> SigningFile(string who, Guid id)
    {
        var response = await TryFile(who, id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    async Task<HttpResponseMessage> TrySend(string who, Guid id, byte[] file) => await (await As(who)).PostAsync($"/api/approvals/{id}/signature", new ByteArrayContent(file));

    async Task<byte[]> SendSigned(string who, Guid id)
    {
        var signed = Pdfs.SignedBy(cards[who], await SigningFile(who, id));
        await Ok(TrySend(who, id, signed));
        return signed;
    }

    static string Print(X509Certificate2 card) => Convert.ToHexStringLower(SHA256.HashData(card.RawData));

    async Task<JobTicket> Report(string who, Func<PersonalResult, PersonalResult>? change = null)
    {
        var engine = Engine(Main);
        var job = (await Claim(engine, "verifypersonal"))!;
        var good = new PersonalResult(true, true, true, Clock.GetUtcNow(), "測試 " + who, true, true, 1, Print(cards[who]), false, false);
        await Done(engine, job, change?.Invoke(good) ?? good);
        return job;
    }

    async Task<JsonElement> Signer(Guid id, int at = 0) => (await Get(await As("member"), $"/api/approvals/{id}")).GetProperty("signers")[at];

    [Fact]
    public async Task Signers_go_in_order_and_the_document_comes_into_force_after_the_last()
    {
        var (id, _, version) = await Waiting("clerk", "boss");
        Assert.Equal((ApprovalState.Signing, 1, Stage.InReview), await Now(id));
        Assert.Equal(1, await Told("clerk", NoticeKind.YourTurn));
        Assert.Equal(1, await Told("boss", NoticeKind.YourTurn)); // For the approval only.
        Assert.Equal(id, (await Get(await As("clerk"), "/api/inbox?view=Waiting")).GetProperty("items")[0].GetProperty("id").GetGuid());
        await Refused(409, "not_your_turn", TryFile("boss", id));

        Assert.Equal(Final, await SigningFile("clerk", id));
        var first = await SendSigned("clerk", id);
        Assert.Equal("Checking", (await Signer(id)).GetProperty("state").GetString());
        await Refused(409, "checking", TrySend("clerk", id, first));
        var engine = Engine(Main);
        var ticket = (await Claim(engine, "verifypersonal"))!;
        Assert.Equal(first, await Fetch(engine, ticket));
        Assert.Equal(Final, await Fetch(engine, ticket, ticket.Previous!.Url));
        Assert.Equal(authority.List().Length, Convert.FromBase64String(Assert.Single(ticket.Crls!)).Length);
        await Done(engine, ticket, new PersonalResult(true, true, true, null, "測試 clerk", true, true, 1, Print(cards["clerk"]), false, false));

        // Without a trusted time stamp the record says when the platform received it.
        var done = await Signer(id);
        Assert.Equal(("Signed", false), (done.GetProperty("state").GetString(), done.GetProperty("timeStamped").GetBoolean()));
        Assert.Equal((ApprovalState.Signing, 1, Stage.InReview), await Now(id));
        Assert.Equal(2, await Told("boss", NoticeKind.YourTurn));
        Assert.Equal(first, await SigningFile("boss", id));

        var last = await SendSigned("boss", id);
        await Report("boss");
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
        var link = await Json(await (await As("member")).PostAsJsonAsync($"/api/versions/{version}/signed", new { }));
        Assert.Equal(last, await (await As("member")).GetByteArrayAsync(link.GetProperty("url").GetString()));
        Assert.Equal(1, await Told("member", NoticeKind.Finished));
        await using var db = Db();
        Assert.Equal(2, await db.AuditEvents.CountAsync(a => a.Action == "approval.sign.personal"));
    }

    [Theory]
    [InlineData("certificate", "wrong_certificate")]
    [InlineData("revoked", "revoked")]
    [InlineData("untrusted", "not_trusted")]
    [InlineData("invalid", "signature_invalid")]
    [InlineData("changed", "content_differs")]
    [InlineData("twice", "content_differs")]
    [InlineData("earlier", "earlier_broken")]
    [InlineData("early", "bad_time")]
    [InlineData("locked", "locked")]
    public async Task Another_persons_certificate_is_refused(string wrong, string problem)
    {
        var (id, _, version) = await Waiting("clerk", "boss");
        await SendSigned("clerk", id);
        await Report("clerk", r => wrong switch
        {
            "certificate" => r with { Certificate = Print(cards["boss"]) },
            "revoked" => r with { Trusted = false, Revoked = true },
            "untrusted" => r with { Trusted = false },
            "invalid" => r with { Valid = false },
            "changed" => r with { Unchanged = false },
            "twice" => r with { Added = 2 },
            "earlier" => r with { EarlierSignaturesValid = false },
            "early" => r with { Timestamp = Clock.GetUtcNow().AddDays(-1) },
            _ => r with { Locked = true },
        });
        var signer = await Signer(id);
        Assert.Equal(("Turn", problem), (signer.GetProperty("state").GetString(), signer.GetProperty("problem").GetString()));
        Assert.True(signer.GetProperty("problemText").GetString()!.Length > 8);
        Assert.Equal((ApprovalState.Signing, 1, Stage.InReview), await Now(id));
        // Nothing is lost: the same person may send a better file.
        Assert.Equal(Final, await SigningFile("clerk", id));
        await SendSigned("clerk", id);
        await Report("clerk");
        Assert.Equal("Signed", (await Signer(id)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_last_signer_may_lock_the_file()
    {
        var (id, _, _) = await Waiting("clerk");
        await SendSigned("clerk", id);
        await Report("clerk", r => r with { Locked = true });
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
    }

    [Fact]
    public async Task A_changed_file_is_refused_and_can_be_sent_again()
    {
        var (id, _, _) = await Waiting("clerk");
        var file = await SigningFile("clerk", id);
        var changed = Pdfs.SignedBy(cards["clerk"], file);
        changed[Encoding.Latin1.GetString(changed).IndexOf("ten thousand", StringComparison.Ordinal)] ^= 1;
        await Refused(422, "not_this_file", TrySend("clerk", id, changed));
        await Refused(422, "not_signed", TrySend("clerk", id, file));
        await Refused(422, "not_this_file", TrySend("clerk", id, "hello"u8.ToArray()));
        await SendSigned("clerk", id);
        await Report("clerk");
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
    }

    [Fact]
    public async Task The_files_of_an_open_case_are_checked_against_the_backup()
    {
        async Task<IReadOnlyList<string>> Missing()
        {
            await using var scope = Main.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<Backup>().Check();
        }
        var (id, _, version) = await Waiting("clerk");
        await SendSigned("clerk", id);
        Assert.Empty(await Missing());
        await using var db = Db();
        var zone = (await db.Versions.SingleAsync(v => v.Id == version)).Zone;
        await Fixture.Objects.Delete(zone, (await db.Approvals.Include(a => a.Signatures).SingleAsync(a => a.Id == id)).Signatures.Single().CheckKey!);
        Assert.Contains("個人簽署", Assert.Single(await Missing()));
        await Fixture.Objects.Delete(zone, (await db.Renditions.SingleAsync(r => r.ApprovalId == id)).Key("rendition.pdf"));
        Assert.Equal(2, (await Missing()).Count);
    }

    [Fact]
    public async Task An_unregistered_signer_cannot_be_named()
    {
        var (_, version) = await Controlled();
        async Task Bad(params string[] who) => await Refused(422, "bad_signers", TrySubmit("member", version, terms: new { signers = who.Select(w => Ids[w]) }));
        Assert.Equal(2, (await Get(await As("member"), "/api/people/signers")).GetArrayLength());
        await Bad("hr");
        await Bad();
        await Bad("clerk", "clerk");
        await Refused(422, "bad_signers", TrySubmit("member", version));
        await Ok((await As("admin")).DeleteAsync($"/api/admin/people/{Ids["clerk"]}/certificate"));
        await Bad("clerk");
        await using (var db = Db()) await db.People.Where(p => p.Id == Ids["boss"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.Active, false));
        await Bad("boss");
        Assert.Empty((await Get(await As("member"), "/api/people/signers")).EnumerateArray());
    }

    [Fact]
    public async Task Only_administrators_register_certificates_of_the_own_authority()
    {
        await Refused(403, "duty_required", Register("clerk", cards["clerk"], "member"));
        using var stranger = new Authority();
        await Refused(422, "bad_certificate", Register("clerk", stranger.Card("測試 clerk")));
        await Refused(422, "bad_certificate", Register("clerk", authority.Card("過期", -1)));
        await Refused(422, "bad_certificate", (await As("admin")).PutAsync($"/api/admin/people/{Ids["clerk"]}/certificate", new ByteArrayContent("x"u8.ToArray())));
        await Refused(409, "certificate_taken", Register("hr", cards["clerk"]));
        var seen = await Get(await As("admin"), $"/api/admin/people/{Ids["clerk"]}/certificate");
        Assert.Equal(Print(cards["clerk"]), seen.GetProperty("thumbprint").GetString());
        await using var db = Db();
        Assert.Equal(2, await db.AuditEvents.CountAsync(a => a.Action == "person.certificate"));
        Assert.Equal(1, await db.Notices.CountAsync(n => n.PersonId == Ids["clerk"] && n.Kind == NoticeKind.CertificateChanged));
    }

    [Fact]
    public async Task Outsiders_do_not_learn_about_the_file()
    {
        var (id, _, _) = await Waiting("clerk");
        await Refused(404, "not_found", TryFile("hr", id));
        await Refused(404, "not_found", TrySend("hr", id, Final));
        await Refused(409, "not_your_turn", TryFile("member", id));
        await Refused(409, "not_your_turn", TryFile("admin", id));
        await Refused(409, "not_your_turn", Act("boss", id, "decline", new { comment = "no" }));
    }

    [Fact]
    public async Task Someone_from_another_department_reads_only_while_it_is_their_turn()
    {
        cards["hr"] = authority.Card("測試 hr");
        await Ok(Register("hr", cards["hr"]));
        var (id, document, _) = await Waiting("hr", "clerk");
        async Task<HttpStatusCode> Opens() => (await (await As("hr")).GetAsync($"/api/documents/{document}")).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Opens());
        await SendSigned("hr", id);
        await Report("hr");
        Assert.Equal(HttpStatusCode.NotFound, await Opens());
        await Refused(409, "not_your_turn", TryFile("hr", id));
        var (_, later, _) = await Waiting("clerk", "hr");
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("hr")).GetAsync($"/api/documents/{later}")).StatusCode);
        Assert.Equal("Signing", (await Get(await As("hr"), $"/api/approvals/{id}")).GetProperty("state").GetString()); // The case itself stays on record for them.
    }

    [Fact]
    public async Task The_requester_may_be_a_signer()
    {
        cards["member"] = authority.Card("測試 member");
        await Ok(Register("member", cards["member"]));
        var (id, _, _) = await Waiting("member");
        Assert.Contains("sign", (await Get(await As("member"), $"/api/approvals/{id}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        await SendSigned("member", id);
        await Report("member");
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id));
    }

    [Fact]
    public void An_empty_file_of_authorities_means_personal_signing_is_off()
    {
        var path = Path.GetTempFileName(); // What deploy/up.sh puts there until somebody adds the authorities.
        Roots roots = new(new ConfigurationBuilder().AddInMemoryCollection([new("Signing:PersonalRootsPath", path)]).Build());
        Assert.False(roots.Personal);
        File.Delete(path);
    }

    [Fact]
    public async Task A_signer_may_decline_and_the_requester_may_withdraw()
    {
        var (id, document, version) = await Waiting("clerk");
        await Ok(Act("clerk", id, "decline", new { comment = "Wrong amount" }));
        Assert.Equal("Wrong amount", (await Get(await As("member"), $"/api/approvals/{id}")).GetProperty("problem").GetString());
        Assert.Equal((ApprovalState.Returned, 1, Stage.Draft), await Now(id));
        Assert.Equal(1, await Told("member", NoticeKind.Returned));
        var again = await Submit("member", version, terms: new { signers = new[] { Ids["clerk"] } });
        await Ok(Approve("boss", again));
        await SendSigned("clerk", again);
        await Ok(Act("member", again, "withdraw"));
        Assert.Equal((ApprovalState.Withdrawn, 1, Stage.Draft), await Now(again));
        await Report("clerk"); // Too late, and nothing happens.
        Assert.Equal((ApprovalState.Withdrawn, 1, Stage.Draft), await Now(again));
    }

    [Fact]
    public async Task A_signer_who_left_does_not_block_the_document_for_good()
    {
        var (id, _, _) = await Waiting("clerk");
        await using (var db = Db()) await db.People.Where(p => p.Id == Ids["clerk"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.Active, false));
        await using (var scope = Main.Services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<Overdue>().Run();
        Assert.Equal((ApprovalState.Failed, "signer_left"), ((await Now(id)).State, await Problem(id)));
        await Ok((await As("admin")).PostAsJsonAsync($"/api/admin/approvals/{id}/close", new { note = "改由他人簽署" }));
        Assert.Equal((ApprovalState.Returned, 1, Stage.Draft), await Now(id));
    }

    [Fact]
    public async Task Without_the_list_of_revoked_cards_the_file_waits()
    {
        var (id, _, _) = await Waiting("clerk");
        await SendSigned("clerk", id);
        lists.Down = true;
        Assert.Null(await Claim(Engine(Main), "verifypersonal"));
        Assert.Equal("dependency_unavailable", await Problem(id));
        lists.Down = false;
        Clock.Offset += TimeSpan.FromMinutes(1);
        await Report("clerk");
        Assert.Equal(ApprovalState.Done, (await Now(id)).State);
    }

    [Fact]
    public async Task A_check_that_breaks_down_lets_the_person_try_again()
    {
        var (id, _, _) = await Waiting("clerk");
        await SendSigned("clerk", id);
        var engine = Engine(Main);
        var job = (await Claim(engine, "verifypersonal"))!;
        await Report(engine, job, "fail", new FailReport("crash", false));
        Assert.Equal(("Turn", "check_failed"), ((await Signer(id)).GetProperty("state").GetString(), (await Signer(id)).GetProperty("problem").GetString()));
        await SendSigned("clerk", id);
    }

    [Fact]
    public async Task A_program_that_names_other_lists_cannot_make_the_platform_call_them()
    {
        var (id, _, _) = await Waiting("clerk");
        using var stranger = new Authority();
        await Ok(TrySend("clerk", id, Pdfs.SignedBy(stranger.Card("外人", list: "http://inside.test/secret"), await SigningFile("clerk", id))));
        lists.Asked.Clear();
        Assert.NotNull(await Claim(Engine(Main), "verifypersonal"));
        // Only for the card that is registered. The one in the file belongs to an unknown authority.
        Assert.Equal([Authority.ListAddress], lists.Asked);
    }
}

/// <summary>What keeps a signature provable after its certificate has expired.</summary>
public class LongTermTests(Fixture fixture) : SigningTest(fixture)
{
    async Task Plan()
    {
        await using var scope = Main.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LongTerm>().Plan();
    }

    async Task<(Guid Case, Guid Version, byte[] Signed)> Sealed()
    {
        var (id, _, version) = await Approved();
        await Seal();
        await RunInternal();
        return (id, version, await Verify());
    }

    async Task<byte[]> Extend()
    {
        var engine = Engine(Main);
        var job = (await Claim(engine, "extend"))!;
        var (pdf, place) = Pdfs.Prepare(await Fetch(engine, job));
        await Ok(Put(engine, job, "prepared.pdf", pdf));
        await Done(engine, job, place);
        return pdf;
    }

    async Task<byte[]> Download(Guid version)
    {
        var link = await Json(await (await As("member")).PostAsJsonAsync($"/api/versions/{version}/signed", new { }));
        return await (await As("member")).GetByteArrayAsync(link.GetProperty("url").GetString());
    }

    async Task<bool> Proven(Guid version)
    {
        await using var db = Db();
        var document = await db.Versions.Where(v => v.Id == version).Select(v => v.DocumentId).SingleAsync();
        return (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("versions")[0].GetProperty("longTerm").GetBoolean();
    }

    [Fact]
    public async Task A_signed_file_gets_long_term_data_soon()
    {
        var (id, version, signed) = await Sealed();
        Assert.False(await Proven(version));
        await Plan();
        await Plan(); // The other server.
        var prepared = await Extend();
        Assert.Null(await Claim(Engine(Main), "extend"));
        await RunInternal();
        Assert.Equal(signed, await Download(version)); // Nobody has checked the new file yet.
        var extended = await Verify();
        Assert.Equal(prepared.Length, extended.Length);
        Assert.Equal(signed, extended[..signed.Length]);
        Assert.Equal(extended, await Download(version));
        Assert.True(await Proven(version));
        var file = await Rendition(id);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(signed)), file.SignedSha256); // The first one is still on record.
        await Plan();
        Assert.Null(await Claim(Engine(Main), "extend"));
    }

    [Fact]
    public async Task What_fails_is_tried_again_the_next_day()
    {
        var (id, version, signed) = await Sealed();
        await Plan();
        await Extend();
        await RunInternal();
        await Verify(valid: false);
        Assert.Equal((ApprovalState.Done, 1, Stage.Effective), await Now(id)); // The signature itself is fine.
        Assert.Equal(signed, await Download(version));
        await Plan();
        Assert.Null(await Claim(Engine(Main), "extend"));
        Clock.Offset += TimeSpan.FromHours(25);
        await Plan();
        await Extend();
        await RunInternal();
        var extended = await Verify();
        SignOutAll();
        Assert.Equal(extended, await Download(version));
    }

    [Fact]
    public async Task A_result_that_drops_part_of_the_signed_file_is_refused()
    {
        var (_, version, signed) = await Sealed();
        await Plan();
        var engine = Engine(Main);
        var job = (await Claim(engine, "extend"))!;
        var (pdf, place) = Pdfs.Prepare(Pdfs.Plain("Limit is one million"));
        await Ok(Put(engine, job, "prepared.pdf", pdf));
        await Done(engine, job, place);
        await RunInternal();
        Assert.Null(await Claim(engine, "verify"));
        Assert.Equal(signed, await Download(version));
        Assert.Equal(1, keys.Key.Asked);
    }
}
