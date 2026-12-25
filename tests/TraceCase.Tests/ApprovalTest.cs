using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Spaces;

namespace TraceCase.Tests;

/// <summary>
/// Finance: "boss" manages, "member" works there, "clerk" sits in the sub-department.
/// "admin" is the only person with a duty, so a duty step always means "admin".
/// </summary>
public abstract class ApprovalTest(Fixture fixture) : PipelineTest(fixture)
{
    protected static readonly string Digest = new('a', 64);
    protected DocumentType Notice = null!, Policy = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = Db();
        // Company signatures have their own tests. Here a case is done with its last approval.
        await db.DocumentTypes.ExecuteUpdateAsync(t => t.SetProperty(x => x.Signature, SignatureLevel.S1));
        Notice = await db.DocumentTypes.SingleAsync(t => t.Name == "公告");
        Policy = await db.DocumentTypes.SingleAsync(t => t.Name == "制度");
    }

    /// <summary>An available first draft in the finance space.</summary>
    protected async Task<(Guid Document, Guid Version)> Draft(DocumentType type, string owner = "member", Level level = Level.L2, Space? space = null)
    {
        await using var db = Db();
        var document = World.File(db, space ?? World.FinanceSpace, $"{Guid.NewGuid():n}.docx", Ids[owner], level: level);
        document.TypeId = type.Id;
        var version = db.Versions.Local.Single(v => v.DocumentId == document.Id);
        version.Sha256 = Digest;
        await db.SaveChangesAsync();
        return (document.Id, version.Id);
    }

    protected static object Step(string name = "主管", string who = "RequesterManager", string mode = "Any", Guid? personId = null, string? duty = null, string? fromLevel = null, decimal? fromAmount = null) =>
        new { name, mode, who, personId, duty, fromLevel, fromAmount, dueDays = 2 };

    protected async Task<HttpResponseMessage> SetRoute(DocumentType type, params object[] steps)
    {
        await using var db = Db();
        var revision = await db.Routes.AsNoTracking().Where(r => r.TypeId == type.Id).Select(r => (uint?)r.Revision).SingleOrDefaultAsync();
        return await (await As("admin")).PutAsJsonAsync("/api/admin/routes", new { kind = "Publish", typeId = type.Id, level = (string?)null, steps, revision });
    }

    protected async Task Route(DocumentType type, params object[] steps) => await Json(await SetRoute(type, steps));

    protected async Task<HttpResponseMessage> TrySubmit(string who, Guid version, decimal? amount = null, object? terms = null) =>
        await (await As(who)).PostAsJsonAsync("/api/approvals", new { kind = "Publish", versionId = version, reason = "年度修訂", amount, terms });

    protected async Task<Guid> Submit(string who, Guid version, decimal? amount = null, object? terms = null)
    {
        var id = (await Json(await TrySubmit(who, version, amount, terms))).GetProperty("id").GetGuid();
        await Prepared();
        return id;
    }

    protected async Task<HttpResponseMessage> TryAsk(string who, string kind, Guid version, object? terms = null) =>
        await (await As(who)).PostAsJsonAsync("/api/approvals", new { kind, versionId = version, reason = "季結對帳", terms });

    protected async Task<Guid> Ask(string who, string kind, Guid version, object? terms = null) =>
        (await Json(await TryAsk(who, kind, version, terms))).GetProperty("id").GetGuid();

    /// <summary>The engine looks at the file before anyone is asked. Here it finds nothing it can turn into a PDF.</summary>
    protected virtual async Task Prepared()
    {
        var engine = Engine(Main);
        await Done(engine, (await Claim(engine, "render"))!, new RenderResult(0, 0, null, "no pdf"));
    }

    protected async Task Confirm(string who) =>
        Assert.True((await (await As(who)).PostAsJsonAsync("/api/auth/confirm", new { password = Password })).IsSuccessStatusCode);

    protected async Task<HttpResponseMessage> Act(string who, Guid id, string verb, object? body = null) =>
        await (await As(who)).PostAsJsonAsync($"/api/approvals/{id}/{verb}", body ?? new { });

    protected async Task<HttpResponseMessage> Approve(string who, Guid id)
    {
        await Confirm(who);
        return await Act(who, id, "approve", new { comment = "同意" });
    }

    protected static async Task Ok(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    protected async Task<Approval> Case(Guid id)
    {
        await using var db = Db();
        return await db.Approvals.AsNoTracking().Include(a => a.Steps).ThenInclude(s => s.Seats).ThenInclude(s => s.Decisions).SingleAsync(a => a.Id == id);
    }

    /// <summary>"boss | admin": the people in each step, by login.</summary>
    protected async Task<string> People(Guid id) => string.Join(" | ", (await Case(id)).Steps.OrderBy(s => s.Order)
        .Select(s => string.Join(",", s.Seats.Where(x => x.ReplacedById is null).Select(x => Ids.Single(i => i.Value == x.PersonId).Key).Order())));

    protected async Task<(ApprovalState State, int Step, Stage Stage)> Now(Guid id)
    {
        var a = await Case(id);
        return (a.State, a.CurrentStep, (await Version(a.VersionId)).Stage);
    }

    /// <summary>Gives finance a second manager.</summary>
    protected async Task SecondManager(string who = "hr")
    {
        await using var db = Db();
        db.Add(World.Seat(Ids[who], World.Finance, manager: true));
        await db.SaveChangesAsync();
    }

    protected DateOnly Today => DateOnly.FromDateTime(Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).DateTime);

    protected async Task Delegate(string from, string to, int first = 0, int last = 0) =>
        await Json(await (await As(from)).PutAsJsonAsync("/api/me/delegations", new[] { new { delegateId = Ids[to], from = Today.AddDays(first), to = Today.AddDays(last) } }));
}
