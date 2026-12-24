using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

public class PublishTests(Fixture fixture) : SigningTest(fixture)
{
    async Task TakeEffect()
    {
        await using var scope = Main.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Publishing>().TakeEffect();
    }

    /// <summary>Goes to a time of day in Taipei, so many days from now.</summary>
    void GoTo(int days, int hour, int minute)
    {
        Clock.Offset += new DateTimeOffset(Today.AddDays(days).ToDateTime(new(hour, minute)), TimeSpan.FromHours(8)) - Clock.GetUtcNow();
        SignOutAll();
    }

    async Task<string> Stages(Guid document)
    {
        await using var db = Db();
        return string.Join(" ", await db.Versions.Where(v => v.DocumentId == document).OrderBy(v => v.Number).Select(v => v.Stage.ToString()).ToListAsync());
    }

    async Task<int> Events(Guid document, string action)
    {
        await using var db = Db();
        return await db.AuditEvents.CountAsync(e => e.DocumentId == document && e.Action == action);
    }

    async Task<int?> Reads(string who, Guid document)
    {
        var response = await (await As(who)).GetAsync($"/api/documents/{document}");
        return response.StatusCode == HttpStatusCode.NotFound ? null : (await Json(response)).GetProperty("effectiveVersion").Deserialize<int?>();
    }

    /// <summary>Another available version, as if it had been uploaded and inspected.</summary>
    async Task<Guid> Next(Guid document, int number, Stage stage = Stage.Draft, DateOnly? on = null)
    {
        await using var db = Db();
        var before = await db.Versions.AsNoTracking().SingleAsync(v => v.DocumentId == document && v.Number == 1);
        var version = new Core.Documents.Version
        {
            DocumentId = document, Number = number, Size = before.Size, UploadedById = Ids["member"], Sha256 = before.Sha256, Level = before.Level,
            Safety = Safety.Available, ObjectKey = before.ObjectKey, Stage = stage, EffectiveOn = on,
        };
        db.Add(version);
        await db.SaveChangesAsync();
        await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.CurrentVersion, number));
        return version.Id;
    }

    async Task<Guid> Publish(string who, Guid version, DateOnly? on = null)
    {
        var id = await Submit(who, version, terms: new { effectiveOn = on });
        await Ok(Approve("boss", id));
        await Seal();
        await RunInternal();
        await Verify();
        return id;
    }

    [Fact]
    public async Task Policy_document_travels_from_draft_to_effective()
    {
        var (document, version) = await Controlled();
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.TypeId, Policy.Id));
        Assert.Null(await Reads("viewer", document));
        var id = await Submit("member", version);
        Assert.Equal("boss | admin", await People(id));
        await Ok(Approve("boss", id));
        Assert.Equal((ApprovalState.Open, 2, Stage.InReview), await Now(id));
        await Ok(Approve("admin", id));
        Assert.Equal((ApprovalState.Signing, 2, Stage.InReview), await Now(id));
        await Seal();
        await RunInternal();
        Assert.Null(await Reads("viewer", document)); // Signed but not checked yet.
        await Verify();
        Assert.Equal((ApprovalState.Done, 2, Stage.Effective), await Now(id));
        Assert.Equal((1, Today), (await Reads("viewer", document), (await Version(version)).EffectiveOn));
        Assert.Equal(1, await Events(document, "publish.effective"));
    }

    [Fact]
    public async Task Future_date_waits_and_todays_date_is_immediate()
    {
        GoTo(1, 9, 0);
        var (document, version) = await Controlled();
        await Publish("member", version, Today);
        Assert.Equal("Effective", await Stages(document));

        var (later, second) = await Controlled();
        await Publish("member", second, Today.AddDays(1));
        await TakeEffect();
        Assert.Equal(("Approved", null), (await Stages(later), await Reads("viewer", later)));
        GoTo(0, 23, 59); // Already tomorrow in UTC+9, still today in Taipei. UTC changes its day at 08:00.
        await TakeEffect();
        Assert.Equal(("Approved", null), (await Stages(later), await Reads("viewer", later)));
        GoTo(1, 0, 1);
        Assert.Equal(1, await Reads("viewer", later)); // Readers do not wait for the timer.
        await TakeEffect();
        Assert.Equal("Effective", await Stages(later));
    }

    [Fact]
    public async Task New_effective_version_retires_the_old_one_in_one_step()
    {
        var (document, first) = await Controlled();
        await Publish("member", first);
        var second = await Next(document, 2);
        await Publish("member", second, Today.AddDays(1));
        Assert.Equal(("Effective Approved", 1), (await Stages(document), await Reads("viewer", document)));
        GoTo(1, 9, 0);
        Assert.Equal(2, await Reads("viewer", document));
        await TakeEffect();
        Assert.Equal(("Retired Effective", 2), (await Stages(document), await Reads("viewer", document)));

        var third = await Next(document, 3);
        await Publish("member", third);
        Assert.Equal("Retired Retired Effective", await Stages(document));
    }

    [Fact]
    public async Task A_version_overtaken_by_a_newer_one_never_comes_back()
    {
        var (document, _) = await Controlled();
        await Next(document, 2, Stage.Approved, Today.AddDays(2));
        await Next(document, 3, Stage.Effective, Today);
        GoTo(2, 9, 0);
        await TakeEffect();
        Assert.Equal(("Draft Retired Effective", 3), (await Stages(document), await Reads("viewer", document)));
    }

    [Fact]
    public async Task Two_apis_apply_the_same_date_once()
    {
        var (document, _) = await Controlled();
        await Next(document, 2, Stage.Effective, Today.AddDays(-3));
        await Next(document, 3, Stage.Approved, Today);
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => TakeEffect()));
        Assert.Equal("Draft Retired Effective", await Stages(document));
        Assert.Equal((1, 1), (await Events(document, "publish.effective"), await Events(document, "publish.retire")));
    }

    [Fact]
    public async Task File_that_cannot_become_a_pdf_is_refused_for_S2()
    {
        var (document, version) = await Controlled();
        await using (var db = Db()) await db.Documents.Where(d => d.Id == document).ExecuteUpdateAsync(d => d.SetProperty(x => x.Name, "名單.csv"));
        await Refused(422, "not_printable", TrySubmit("member", version));
        Assert.Equal("Draft", await Stages(document));
        await using (var db = Db()) await db.DocumentTypes.ExecuteUpdateAsync(t => t.SetProperty(x => x.Signature, SignatureLevel.S1));
        await Ok(TrySubmit("member", version));
    }

    [Fact]
    public async Task L5_or_unreleased_versions_cannot_be_submitted()
    {
        var (document, version) = await Controlled();
        async Task Set(Safety safety, Level level)
        {
            await using var db = Db();
            await db.Versions.Where(v => v.Id == version).ExecuteUpdateAsync(v => v.SetProperty(x => x.Safety, safety).SetProperty(x => x.Level, level));
        }
        foreach (var safety in Enum.GetValues<Safety>().Where(s => s != Safety.Available))
        {
            await Set(safety, Level.L2);
            Assert.False((await TrySubmit("member", version)).IsSuccessStatusCode, safety.ToString());
        }
        await Set(Safety.Available, Level.L5);
        await Refused(422, "l5_not_available", TrySubmit("member", version));
        Assert.Equal("Draft", await Stages(document));
    }

    [Theory]
    [InlineData(Stage.Draft, "submit", "submit", null)]
    [InlineData(Stage.InReview, null, "sign", "gone")]
    [InlineData(Stage.Approved, null, null, "gone")]
    [InlineData(Stage.Effective, "revise", "revise", null)]
    [InlineData(Stage.Retired, "revise", "revise", "gone")]
    public async Task Primary_action_follows_stage_and_person(Stage stage, string? requester, string? manager, string? viewer)
    {
        var (document, version) = await Controlled();
        Guid? id = null;
        if (stage == Stage.InReview) id = await Submit("member", version);
        else
        {
            await using var db = Db();
            DateOnly? on = stage switch { Stage.Approved => Today.AddDays(1), >= Stage.Effective => Today, _ => null };
            await db.Versions.Where(v => v.Id == version).ExecuteUpdateAsync(v => v.SetProperty(x => x.Stage, stage).SetProperty(x => x.EffectiveOn, on));
        }
        async Task<string?> For(string who)
        {
            var response = await (await As(who)).GetAsync($"/api/documents/{document}");
            if (!response.IsSuccessStatusCode) return "gone";
            var view = await Json(response);
            Assert.Equal(who is "viewer" ? null : id, view.GetProperty("versions")[0].GetProperty("approvalId").Deserialize<Guid?>());
            return view.GetProperty("primaryAction").GetString();
        }
        // A draft of a controlled document does not exist for viewers.
        Assert.Equal((requester, manager, stage == Stage.Draft ? "gone" : viewer), (await For("member"), await For("boss"), await For("viewer")));
        if (id is null) return;
        await Ok(Approve("boss", id.Value));
        Assert.Null(await For("boss")); // Signed already.
    }

    [Fact]
    public async Task Plain_documents_have_no_primary_action()
    {
        var view = await Get(await As("boss"), $"/api/documents/{World.Budget.Id}");
        Assert.Equal(JsonValueKind.Null, view.GetProperty("primaryAction").ValueKind);
    }

    [Fact]
    public async Task The_signed_copy_is_offered_on_its_own_version()
    {
        var (document, version) = await Controlled();
        await Publish("member", version);
        await Next(document, 2);
        var versions = (await Get(await As("member"), $"/api/documents/{document}")).GetProperty("versions").EnumerateArray().ToList();
        Assert.Equal([JsonValueKind.Null, JsonValueKind.String], versions.Select(v => v.GetProperty("signedAt").ValueKind));
    }

    [Fact]
    public async Task Lowering_the_level_takes_the_signed_copy_along()
    {
        var (document, version) = await Controlled(Level.L4);
        var published = await Publish("member", version);
        var before = await Rendition(published);
        var id = await Ask("member", "LowerLevel", version, new { level = "L2" });
        await Ok(Approve("boss", id));
        await Ok(Approve("admin", id));
        await RunInternal();
        Assert.Equal((ApprovalState.Done, Level.L2), ((await Case(id)).State, (await Version(version)).Level));
        var member = await As("member");
        var link = await Json(await member.PostAsJsonAsync($"/api/versions/{version}/signed", new { }));
        var signed = await member.GetByteArrayAsync(link.GetProperty("url").GetString());
        Assert.Equal(before.SignedSha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(signed)));
        Assert.Empty(await Fixture.Objects.List(Core.Storage.Zone.L4, Core.Signing.SealOutcome.Folder(published)));
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync($"/api/approvals/{published}/pages/1")).StatusCode);
    }

    [Fact]
    public async Task Retired_document_stays_readable_for_editors_only()
    {
        var (document, version) = await Controlled();
        await Publish("member", version);
        Task<HttpResponseMessage> Retire(HttpClient who, string reason = "已由新制度取代") => who.PostAsJsonAsync($"/api/documents/{document}/retire", new { reason });
        await Refused(403, "forbidden", Retire(await As("member")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Retire(await As("boss"), " ")).StatusCode);
        await Ok(Retire(await As("boss")));
        Assert.Equal("Retired", await Stages(document));
        Assert.Null(await Reads("viewer", document));
        Assert.Equal(HttpStatusCode.OK, (await (await As("member")).GetAsync($"/api/documents/{document}")).StatusCode);
        await Refused(409, "not_effective", Retire(await As("boss")));
        await using var db = Db();
        var detail = (await db.AuditEvents.SingleAsync(e => e.DocumentId == document && e.Action == "publish.retire")).Detail!;
        Assert.Equal("已由新制度取代", detail.RootElement.GetProperty("reason").GetString());
    }
}
