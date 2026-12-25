using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class DestructionTests(Fixture fixture) : GovernanceTest(fixture)
{
    /// <summary>Two inspected versions with previews, archived, and kept long enough.</summary>
    async Task<(Guid Document, Guid[] Versions)> Old(int retired = -800)
    {
        var (document, first) = await Publish($"{Guid.NewGuid():n}.docx", Encoding.UTF8.GetBytes("first " + Guid.NewGuid()));
        var (_, second) = await Publish("again.docx", Encoding.UTF8.GetBytes("second " + Guid.NewGuid()), Level.L3, documentId: document, baseVersion: 1);
        await Rule(Policy, 2);
        await using var db = Db();
        foreach (var id in new[] { first, second })
        {
            var version = await db.Versions.AsNoTracking().SingleAsync(v => v.Id == id);
            await Fixture.Objects.Write(version.Zone, version.PageKey(1), new MemoryStream("{}"u8.ToArray()));
            db.Passages.Add(Core.Search.Passage.Of(id, 1, "內文"));
        }
        await db.SaveChangesAsync();
        await db.Versions.Where(v => v.DocumentId == document).ExecuteUpdateAsync(v => v.SetProperty(x => x.Stage, Stage.Retired)
            .SetProperty(x => x.EffectiveOn, Today.AddDays(retired - 100)).SetProperty(x => x.RetiredOn, Today.AddDays(retired)).SetProperty(x => x.PreviewPages, 1));
        await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Policy.Id));
        await Ok(TryPost("boss", $"/api/documents/{document}/archive"));
        return (document, [first, second]);
    }

    async Task<List<string>> Files(IEnumerable<Guid> versions)
    {
        List<string> all = [];
        foreach (var zone in Enum.GetValues<Zone>())
            foreach (var id in versions)
                foreach (var folder in new[] { $"versions/{id:n}", $"previews/{id:n}/" }) all.AddRange((await Fixture.Objects.List(zone, folder)).Select(k => $"{zone}/{k}"));
        return all;
    }

    Task<HttpResponseMessage> TryDestroy(string who, Guid document) => TryPost(who, $"/api/documents/{document}/destroy", new { note = "保存期滿" });

    async Task<Guid> Destroy(Guid document) => (await Json(await TryDestroy("boss", document))).GetProperty("id").GetGuid();

    [Fact]
    public async Task Every_copy_is_gone_and_the_digests_remain()
    {
        var (document, versions) = await Old();
        // A copy that a lost server left at another level must go too.
        await Fixture.Objects.Write(Zone.L4, $"versions/{versions[0]:n}", new MemoryStream("left behind"u8.ToArray()));
        Assert.True((await Files(versions)).Count >= 5);
        string[] digests;
        await using (var db = Db()) digests = await db.Versions.Where(v => v.DocumentId == document).OrderBy(v => v.Number).Select(v => v.Sha256!).ToArrayAsync();

        var id = await Destroy(document);
        Assert.Equal("admin", await People(id));
        var signer = await Get(await As("admin"), $"/api/approvals/{id}");
        Assert.False(signer.GetProperty("canRead").GetBoolean()); // Deciding about the end of a document is no reason to read it.
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("admin")).GetAsync($"/api/documents/{document}")).StatusCode);
        await Ok(Approve("admin", id));
        Assert.Equal(ApprovalState.Signing, (await Case(id)).State);
        await RunInternal();

        Assert.Equal(ApprovalState.Done, (await Case(id)).State);
        Assert.Empty(await Files(versions));
        await using var after = Db();
        Assert.Equal(0, await after.Passages.CountAsync(p => versions.Contains(p.VersionId)));
        Assert.All(await after.Versions.Where(v => v.DocumentId == document).ToListAsync(), v => Assert.Equal((null, 0, null), (v.ObjectKey, v.PreviewPages, v.Findings)));
        var certificate = await Get(await As("boss"), $"/api/approvals/{id}/certificate");
        Assert.Equal(digests, certificate.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("sha256").GetString()));
        Assert.Contains("備份", certificate.GetProperty("backups").GetString());
        Assert.Equal("測試 admin", certificate.GetProperty("approvedBy")[0].GetString());
    }

    [Fact]
    public async Task A_hold_after_the_approval_still_wins()
    {
        var (document, versions) = await Old();
        var id = await Destroy(document);
        await Ok(Approve("admin", id));
        var hold = await Hold(document);
        await RunInternal();
        var now = await Case(id);
        Assert.Equal((ApprovalState.Failed, "legal_hold"), (now.State, now.Problem));
        Assert.NotEmpty(await Files(versions));
        await Ok(TryPost("admin", $"/api/records/holds/{hold}/release", new { note = "和解" }));
        await Ok(TryPost("admin", $"/api/admin/approvals/{id}/retry"));
        await RunInternal();
        Assert.Equal(ApprovalState.Done, (await Case(id)).State);
        Assert.Empty(await Files(versions));
    }

    [Fact]
    public async Task Running_twice_makes_one_certificate()
    {
        var (document, versions) = await Old();
        var id = await Destroy(document);
        await Ok(Approve("admin", id));
        // A server is lost in the middle: the decision is final, some files are gone, the job is still open.
        await using (var db = Db())
        {
            await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.DestroyedAt, Clock.GetUtcNow()));
            var version = await db.Versions.AsNoTracking().SingleAsync(v => v.Id == versions[0]);
            await Fixture.Objects.Delete(version.Zone, version.ObjectKey!);
        }
        await Refused(422, "document_missing", TryPost("admin", $"/api/records/holds/{await Hold()}/documents", new { documentIds = new[] { document } }));
        await RunInternal();
        Assert.Equal(ApprovalState.Done, (await Case(id)).State);
        Assert.Empty(await Files(versions));
        await using var after = Db();
        Assert.Equal(1, await after.DestructionCertificates.CountAsync(c => c.DocumentId == document));
    }

    [Fact]
    public async Task Too_early_or_held_cannot_be_requested()
    {
        var (early, _) = await Old(-100);
        await Refused(409, "too_early", TryDestroy("boss", early));
        await using (var db = Db()) await db.DocumentTypes.Where(t => t.Id == Policy.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.RetentionYears, (int?)null));
        await Refused(409, "no_retention", TryDestroy("boss", early));
        var (document, _) = await Old();
        await Refused(403, "forbidden", TryDestroy("member", document));
        await Refused(404, "not_found", TryDestroy("hr", document));
        await Hold(document);
        await Refused(409, "legal_hold", TryDestroy("boss", document));
        var (open, _) = await Published(Policy);
        await Refused(409, "still_in_use", TryDestroy("boss", open));
    }

    [Fact]
    public async Task An_ordinary_document_waits_thirty_days_in_the_bin()
    {
        var (document, version) = await Publish("旅遊照片.txt", "x"u8.ToArray());
        await Refused(409, "still_in_use", TryDestroy("boss", document));
        await Ok(Delete("member", document));
        await Refused(409, "too_early", TryDestroy("boss", document));
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.DeletedAt, Clock.GetUtcNow().AddDays(-31)));
        var id = await Destroy(document);
        await Refused(409, "already_requested", TryDestroy("boss", document));
        await Ok(Approve("admin", id));
        // Nobody may take it back out once the files are about to go.
        await Refused(409, "being_destroyed", TryPost("boss", $"/api/documents/{document}/restore"));
        await RunInternal();
        Assert.Empty(await Files([version]));
        var bin = await Get(await As("boss"), "/api/documents?scope=Trash");
        Assert.DoesNotContain(document, bin.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("boss")).GetAsync($"/api/documents/{document}")).StatusCode);
        Assert.Equal(1, (await Get(await As("admin"), "/api/records/certificates")).GetArrayLength());
    }

    [Fact]
    public async Task Taking_it_back_out_ends_the_request()
    {
        var (document, _) = await Old();
        var id = await Destroy(document);
        await Ok(TryPost("boss", $"/api/documents/{document}/unarchive"));
        await Refused(409, "still_in_use", Approve("admin", id));
        await Ok(Act("admin", id, "return", new { comment = "仍在使用" }));
        Assert.Equal(ApprovalState.Returned, (await Case(id)).State);
    }

    [Fact]
    public async Task More_files_than_one_listing_holds_are_all_found()
    {
        var folder = $"previews/{Guid.NewGuid():n}/";
        await Parallel.ForEachAsync(Enumerable.Range(0, 1005), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (n, _) => await Fixture.Objects.Write(Zone.L1, $"{folder}{n}", new MemoryStream([1])));
        Assert.Equal(1005, (await Fixture.Objects.List(Zone.L1, folder)).Count);
    }
}
