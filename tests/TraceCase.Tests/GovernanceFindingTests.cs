using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

/// <summary>What the independent review of the governance work found.</summary>
public class GovernanceFindingTests(Fixture fixture) : GovernanceTest(fixture)
{
    static byte[] Bytes => Encoding.UTF8.GetBytes(Guid.NewGuid().ToString());

    [Theory]
    [InlineData("engine")]
    [InlineData("hash")]
    [InlineData("reviewer")]
    public async Task A_bad_new_version_of_a_held_document_is_blocked_and_its_file_kept(string by)
    {
        var (document, _) = await Publish("證物.docx", Bytes);
        await Hold(document);
        var (_, version) = await Upload("again.docx", Bytes, documentId: document, baseVersion: 1, sha256: by == "hash" ? new string('0', 64) : null);
        await RunInternal();
        if (by != "hash")
        {
            var engine = Engine(Main);
            await Done(engine, (await Claim(engine, "inspect"))!, by == "engine" ? Scan(verdict: "blocked", antivirus: "infected", reason: "malware") : Scan(verdict: "opaque"));
        }
        if (by == "reviewer") await Ok(TryPost("admin", $"/api/versions/{version}/clearance", new { approve = false, note = "內容不明" }));
        var blocked = await Version(version);
        Assert.Equal((Safety.Blocked, by switch { "engine" => "malware", "hash" => "hash_mismatch", _ => "rejected" }), (blocked.Safety, blocked.Reason));
        Assert.NotNull(blocked.ObjectKey);
        await using (await Fixture.Objects.Open(Zone.Q, blocked.ObjectKey)) { }
        // Nobody can open it, and the next version can come.
        Assert.False((await (await As("member")).GetAsync($"/api/versions/{version}/pages/1")).IsSuccessStatusCode);
        await Upload("third.docx", Bytes, documentId: document, baseVersion: 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_file_stays_after_seven_days_only_under_a_hold(bool held)
    {
        var (document, version) = await Upload("證物.docx", Bytes);
        await RunInternal();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "inspect"))!, Scan(verdict: "blocked", reason: "secret"));
        if (held) await Hold(document);
        Clock.Offset += TimeSpan.FromDays(8);
        await using (var scope = Main.Services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<JobRunner>().CleanUp();
        Assert.Equal(held, (await Version(version)).ObjectKey is not null);
    }

    [Fact]
    public async Task A_held_document_that_was_never_released_keeps_its_name()
    {
        var (document, _) = await Upload("證物.docx", Bytes);
        await RunInternal();
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "inspect"))!, Scan(verdict: "blocked", reason: "active_content"));
        await Hold(document);
        await Refused(409, "name_exists", TryPost("clerk", "/api/uploads", new { spaceId = World.FinanceSpace.Id, name = "證物.docx", size = 3 }));
    }

    [Fact]
    public async Task A_destruction_that_has_begun_can_only_be_finished()
    {
        var (document, version) = await Published(Policy, -900, -800);
        await Rule(Policy, 1);
        await Ok(TryPost("boss", $"/api/documents/{document}/archive"));
        var id = (await Json(await TryPost("boss", $"/api/documents/{document}/destroy", new { note = "期滿" }))).GetProperty("id").GetGuid();
        await Ok(Approve("admin", id));
        await using (var db = Db())
        {
            // The server was lost three times after the decision.
            await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.DestroyedAt, Clock.GetUtcNow()));
            await db.Jobs.Where(j => j.Kind == JobKind.Destroy).ExecuteUpdateAsync(j => j.SetProperty(x => x.State, JobState.Failed));
            await db.Approvals.Where(a => a.Id == id).ExecuteUpdateAsync(a => a.SetProperty(x => x.State, ApprovalState.Failed).SetProperty(x => x.Problem, "crash"));
        }
        await Refused(409, "destruction_started", TryPost("boss", $"/api/approvals/{id}/withdraw"));
        await Refused(409, "destruction_started", TryPost("admin", $"/api/admin/approvals/{id}/close", new { note = "不處理了" }));
        Assert.DoesNotContain("withdraw", (await Get(await As("boss"), $"/api/approvals/{id}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        await Ok(TryPost("admin", $"/api/admin/approvals/{id}/retry"));
        await RunInternal();
        Assert.Equal(ApprovalState.Done, (await Case(id)).State);
        await using var after = Db();
        Assert.Equal(1, await after.DestructionCertificates.CountAsync(c => c.DocumentId == document));
    }

    [Fact]
    public async Task A_type_with_held_documents_keeps_its_time()
    {
        await Rule(Policy, 10, "Effective");
        var (document, _) = await Published(Policy);
        var hold = await Hold(document);
        async Task<HttpResponseMessage> To(int? years, string from) => await Send(await As("admin"), HttpMethod.Patch, $"/api/admin/document-types/{Policy.Id}",
            new { name = Policy.Name, signature = "S1", active = true, retentionYears = years, retentionFrom = from }, 0);
        await Refused(409, "legal_hold", To(1, "Effective"));
        await Ok(To(10, "Retired")); // Counts from a later day, so it only gets longer.
        await Refused(409, "legal_hold", To(10, "Effective"));
        await Ok(To(12, "Retired"));
        await Refused(409, "legal_hold", To(null, "Retired"));
        await Ok(TryPost("admin", $"/api/records/holds/{hold}/release", new { note = "結案" }));
        await Refused(409, "retention_shorter", To(1, "Effective")); // It was in force, so the end of the case changes nothing.
    }

    [Fact]
    public async Task Counting_from_an_earlier_day_is_shorter_too()
    {
        await Rule(Policy, 5, "Retired");
        await Rule(Notice, 5, "Effective");
        var (document, _) = await Published(Policy, -2200);
        var boss = await As("boss");
        var now = await Get(boss, $"/api/documents/{document}");
        Task<HttpResponseMessage> To(Guid type) => Send(boss, HttpMethod.Patch, $"/api/documents/{document}",
            new { name = now.GetProperty("name").GetString(), responsibleId = Ids["member"], typeId = type }, now.GetProperty("revision").GetUInt32());
        await Refused(409, "retention_shorter", To(Notice.Id));
        await Rule(Notice, null);
        await Refused(409, "retention_shorter", To(Notice.Id)); // From there it could go to the bin.
        await Rule(Notice, 5, "Retired");
        await Ok(To(Notice.Id));
    }

    [Fact]
    public async Task A_personal_space_can_be_handed_on_a_second_time()
    {
        var spaces = await Get(await As("member"), "/api/spaces");
        var space = spaces.EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "Personal").GetProperty("id").GetGuid();
        Guid draft, other;
        await using (var db = Db())
        {
            db.Add(World.Seat((await db.People.SingleAsync(p => p.Login == "hr")).Id, World.Finance));
            draft = World.File(db, await db.Spaces.SingleAsync(s => s.Id == space), "私人草稿.docx", Ids["member"]).Id;
            await db.SaveChangesAsync();
            await db.Documents.Where(d => d.Id != draft && d.ResponsibleId == Ids["hr"]).ExecuteUpdateAsync(d => d.SetProperty(x => x.ResponsibleId, Ids["boss"]));
        }
        await Leave("member", "clerk");
        await using (var db = Db())
        {
            // Not theirs by name: the successor of the first one only looked after the space.
            other = World.File(db, await db.Spaces.SingleAsync(s => s.Id == space), "另一份.docx", Ids["member"]).Id;
            await db.SaveChangesAsync();
        }
        await Leave("clerk", "boss");
        await using var after = Db();
        Assert.Equal([Ids["boss"], Ids["boss"]], await after.Documents.Where(d => d.Id == draft || d.Id == other).Select(d => d.ResponsibleId).ToListAsync());
        Assert.Contains("manage", (await Get(await As("boss"), $"/api/documents/{draft}")).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
    }

    async Task Leave(string who, string successor)
    {
        var admin = await As("admin");
        var person = (await Get(admin, $"/api/admin/people?q={who}")).GetProperty("items").EnumerateArray().Single(p => p.GetProperty("login").GetString() == who);
        await Ok(Send(admin, HttpMethod.Patch, $"/api/admin/people/{Ids[who]}", new { active = false }, person.GetProperty("revision").GetUInt32()));
        await using var db = Db();
        var id = await db.Handovers.Where(h => h.PersonId == Ids[who] && h.DoneAt == null).Select(h => h.Id).SingleAsync();
        await Ok(TryPost("boss", $"/api/handovers/{id}", new { successorId = Ids[successor] }));
    }

    [Fact]
    public async Task The_owner_who_came_back_gets_their_own_documents()
    {
        Guid draft;
        await Get(await As("member"), "/api/spaces");
        await using (var db = Db())
        {
            draft = World.File(db, await db.Spaces.SingleAsync(s => s.OwnerId == Ids["member"]), "私人草稿.docx", Ids["member"]).Id;
            await db.SaveChangesAsync();
        }
        await Leave("member", "clerk");
        await using (var db = Db()) await db.People.Where(p => p.Id == Ids["member"]).ExecuteUpdateAsync(p => p.SetProperty(x => x.Active, true));
        await Leave("clerk", "boss");
        await using var after = Db();
        Assert.Equal(Ids["member"], await after.Documents.Where(d => d.Id == draft).Select(d => d.ResponsibleId).SingleAsync());
        Assert.False(await after.Grants.AnyAsync(g => g.PrincipalId == Ids["boss"] && after.Spaces.Any(s => s.Id == g.SpaceId && s.OwnerId == Ids["member"])));
    }

    [Fact]
    public async Task A_missing_date_says_why()
    {
        await Rule(Policy, 5);
        await Rule(Notice, null);
        async Task<string?> Why(Guid document) => (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("keeping").GetString();
        var (used, _) = await Published(Policy);
        var (never, _) = await Draft(Policy);
        var (dated, _) = await Published(Policy, -400, -10);
        var (open, _) = await Published(Notice, -400, -10);
        Assert.Equal(["InUse", "NeverInForce", "Dated", "NoRule"], [await Why(used), await Why(never), await Why(dated), await Why(open)]);
        var (untyped, _) = await Publish("草稿.docx", Bytes);
        var (loose, _) = await Draft(Notice);
        Assert.Equal(["NeverInForce", "NeverInForce"], [await Why(untyped), await Why(loose)]);
        var items = (await Get(await As("admin"), "/api/records/documents")).GetProperty("items").EnumerateArray();
        Assert.Equal("InUse", items.Single(d => d.GetProperty("id").GetGuid() == used).GetProperty("keeping").GetString());
    }

    [Fact]
    public async Task The_name_of_a_hold_stays_with_records_staff()
    {
        var (document, _) = await Draft(Notice);
        await Hold(document);
        var events = await Get(await As("member"), $"/api/documents/{document}/events");
        Assert.Contains("hold.add", events.EnumerateArray().Select(e => e.GetProperty("action").GetString()));
        Assert.DoesNotContain("採購爭議", JsonSerializer.Serialize(events, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task Counting_the_events_of_one_person_uses_an_index()
    {
        await using var db = Db();
        Assert.True(await db.Database.SqlQuery<bool>($"""select exists (select from pg_indexes where tablename = 'audit_events' and indexdef like '%(actor_id, at)%') as "Value" """).SingleAsync());
    }

    [Fact]
    public void A_file_with_endless_time_stamps_is_not_followed_down()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        byte[] token = [];
        for (var i = 0; i < 6; i++)
        {
            using var card = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=" + i, key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var cms = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo([1]));
            cms.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(card));
            if (i > 0) cms.SignerInfos[0].AddUnsignedAttribute(new(new System.Security.Cryptography.Oid("1.2.840.113549.1.9.16.2.14"), token));
            token = cms.Encode();
        }
        var pdf = Encoding.ASCII.GetBytes($"%PDF-1.7\n1 0 obj\n<</Type/Sig/Contents <{Convert.ToHexString(token)}>/ByteRange [0 @ # %]>>\nendobj\n");
        var text = Encoding.ASCII.GetString(pdf);
        var (before, after) = (text.IndexOf("Contents <", StringComparison.Ordinal) + 9, text.IndexOf(">/Byte", StringComparison.Ordinal) + 1);
        pdf = Encoding.ASCII.GetBytes(text.Replace("@", before.ToString()).Replace("#", after.ToString()).Replace("%]", "9]"));
        Assert.Equal(["CN=5", "CN=4"], TraceCase.Core.Signing.RevocationLists.Embedded(pdf).Select(c => c.Subject));
    }
}
