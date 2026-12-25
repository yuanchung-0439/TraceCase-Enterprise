using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Governance;
using TraceCase.Core.Jobs;
using TraceCase.Core.Security;
using TraceCase.Core.Sharing;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Api.Endpoints;

public enum ListScope { All, Shared, Trash }
public enum PreviewState { None, Rendering, Ready }

public sealed record RetireInput(string? Reason);
/// <summary>Pending is the state of a newer version that only its uploader and the responsible person know about.</summary>
public sealed record DocumentItem(Guid Id, string Name, Guid SpaceId, string SpaceName, Guid? FolderId, Level Level, int? CurrentVersion,
    DateTimeOffset UpdatedAt, string ResponsibleName, Safety? Pending, DateTimeOffset? DeletedAt);
public sealed record PersonRef(Guid Id, string Name);
public sealed record VersionView(Guid Id, int Number, long Size, string? Sha256, Level? Level, Safety Safety, string? Reason, string? ReviewNote,
    PreviewState Preview, int PreviewPages, string? PreviewNotice, string UploadedBy, DateTimeOffset CreatedAt, Stage Stage, DateOnly? EffectiveOn,
    DateOnly? RetiredOn, Guid? ApprovalId, DateTimeOffset? SignedAt, DateTimeOffset? DownloadUntil, IReadOnlyList<string> Editors, bool LongTerm,
    /// <summary>Until then this person may ask for a review of the blocked file.</summary>
    DateTimeOffset? AppealUntil);
/// <summary>Who keeps others from changing the document, and until when.</summary>
public sealed record CheckOutView(PersonRef Person, DateTimeOffset Until, bool Mine);
public sealed record TypeRef(Guid Id, string Name, SignatureLevel Signature);
/// <summary>PrimaryAction is what this person most likely came for: sign, submit or revise. Null for documents without a type.</summary>
public sealed record DocumentView(Guid Id, string Name, Guid SpaceId, string SpaceName, Guid? FolderId, Level Level, int? CurrentVersion,
    PersonRef Responsible, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, uint Revision, DownloadRule DownloadRule,
    IReadOnlyList<string> Actions, IReadOnlyList<VersionView> Versions, TypeRef? Type, int? EffectiveVersion, string? PrimaryAction, CheckOutView? CheckOut, EditingView? Editing,
    /// <summary>A newer version waits for inspection, also when this editor may not see it yet.</summary>
    bool Pending,
    DateTimeOffset? ArchivedAt, DateOnly? NextReviewOn, DateOnly? RetainUntil, Keeping? Keeping, bool Held);
/// <summary>What the engine wrote for one page. Search went to the index and is never sent to a browser.</summary>
public sealed record StoredPage(string Mode, string Text, string[][]? Rows, string? Image, string? Notice, string Search = "");
public sealed record PageView(string Mode, string Text, string[][]? Rows, string? Image, string? Notice, int Pages, string Watermark);
public sealed record ReviewItem(Guid VersionId, string Name, int Number, string SpaceName, long Size, Level? Level, string? Reason, string UploadedBy,
    DateTimeOffset CreatedAt, bool Mine, string? Antivirus, string? Method,
    /// <summary>Only after an appeal: why it was blocked, what the uploader says, and how often each kind was found.</summary>
    string? Blocked, string? Appeal, IReadOnlyDictionary<string, int>? Found);
public sealed record ReviewInput(bool Approve, string Note);
public sealed record AppealInput(string Note);
public sealed record EventView(long Id, DateTimeOffset At, string? ActorName, string Action, string Result, Guid? DocumentId, string? DocumentName, int? VersionNumber, JsonElement? Detail);

static class DocumentEndpoints
{
    const int PageSize = 50;

    public static void MapDocuments(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/documents", List);
        app.MapGet("/api/documents/{id:guid}", (Guid id, TraceDb db, AccessPolicy access, ApprovalService approvals, CheckOutService checkOuts, EditingService editing, OrganizationCalendar calendar, ExternalSettings external, LevelPolicies policies, HttpContext http) => View(db, access, approvals, checkOuts, editing, calendar, external, policies, http.Actor(), id));
        app.MapPatch("/api/documents/{id:guid}", async (Guid id, DocumentChange change, DocumentService documents, TraceDb db, AccessPolicy access, ApprovalService approvals, CheckOutService checkOuts, EditingService editing, OrganizationCalendar calendar, ExternalSettings external, LevelPolicies policies, HttpContext http) =>
        {
            await documents.Update(http.PersonId(), id, http.Revision(), change);
            return await View(db, access, approvals, checkOuts, editing, calendar, external, policies, http.Actor(), id);
        });
        app.MapGet("/api/document-types", (TraceDb db) => db.DocumentTypes.OrderBy(t => t.Name).AsNoTracking().ToListAsync());
        app.MapPost("/api/admin/document-types", (DocumentTypeInput input, DocumentTypes types, HttpContext http) => types.Save(http.PersonId(), null, input)).RequireDuty(Duty.Records);
        app.MapPatch("/api/admin/document-types/{id:guid}", (Guid id, DocumentTypeInput input, DocumentTypes types, HttpContext http) => types.Save(http.PersonId(), id, input)).RequireDuty(Duty.Records);
        app.MapDelete("/api/documents/{id:guid}", async (Guid id, DocumentService documents, HttpContext http) =>
        {
            await documents.Delete(http.PersonId(), id);
            return Results.NoContent();
        });
        app.MapPost("/api/documents/{id:guid}/retire", async (Guid id, RetireInput input, Publishing publishing, HttpContext http) =>
        {
            await publishing.Retire(http.PersonId(), id, input.Reason);
            return Results.NoContent();
        });
        app.MapPost("/api/documents/{id:guid}/restore", async (Guid id, DocumentService documents, HttpContext http) =>
        {
            await documents.Restore(http.PersonId(), id);
            return Results.NoContent();
        });

        app.MapGet("/api/documents/{id:guid}/shares", async (Guid id, TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            await access.Demand(http.PersonId(), id, DocAction.Share);
            return await SpaceEndpoints.Views(db, db.Grants.Where(g => g.DocumentId == id));
        });
        app.MapPost("/api/documents/{id:guid}/shares", async (Guid id, ShareInput input, DocumentService documents, TraceDb db, HttpContext http) =>
        {
            var grant = await documents.Share(http.PersonId(), id, input);
            return (await SpaceEndpoints.Views(db, db.Grants.Where(g => g.Id == grant.Id))).Single();
        });
        app.MapPost("/api/grants/{id:guid}/resume", async (Guid id, DocumentService documents, HttpContext http) =>
        {
            await documents.Resume(http.PersonId(), id);
            return Results.NoContent();
        });

        app.MapGet("/api/versions/{id:guid}/pages/{number:int}", async (Guid id, int number, TraceDb db, AccessPolicy access, ObjectStore objects,
            AuditLog audit, OrganizationCalendar calendar, HttpContext http) =>
        {
            var version = await access.DemandContent(http.PersonId(), id);
            AccessPolicy.DemandPreview(version);
            if (number < 1 || number > version.PreviewPages) throw new Fault("no_page", "找不到這一頁，或預覽還在產生中。", 404);
            await using var stored = await objects.Open(version.Zone, version.PageKey(number), http.RequestAborted);
            var page = (await JsonSerializer.DeserializeAsync<StoredPage>(stored, Contract.Json, http.RequestAborted))!;
            var name = await db.People.Where(p => p.Id == http.PersonId()).Select(p => p.Name).SingleAsync();
            audit.Append(new(http.PersonId(), "version.view", "ok", version.Document.SpaceId, version.DocumentId, id, new { page = number }));
            await db.SaveChangesAsync();
            http.Response.Headers.CacheControl = "no-store";
            return new PageView(page.Mode, page.Text, page.Rows, page.Image, page.Notice, version.PreviewPages,
                $"{name} · {version.DocumentId.ToString("n")[^8..]} · v{version.Number} · {calendar.Local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");
        });

        app.MapGet("/api/reviews", async (TraceDb db, HttpContext http) =>
        {
            var me = http.PersonId();
            // shortcut: shows the 200 oldest; page it if a queue ever grows that long.
            var rows = await db.Versions.Where(v => v.Safety == Safety.NeedsReview && v.Document.DeletedAt == null).OrderBy(v => v.CreatedAt).Take(200)
                .Select(v => new
                {
                    Version = v, v.Document.Name, Mine = v.UploadedById == me || db.VersionEditors.Any(e => e.VersionId == v.Id && e.PersonId == me),
                    Space = db.Spaces.Where(s => s.Id == v.Document.SpaceId).Select(s => s.Name).First(),
                    By = db.People.Where(p => p.Id == v.UploadedById).Select(p => p.Name).First(),
                }).AsNoTracking().ToListAsync();
            return rows.Select(r =>
            {
                var found = r.Version.Findings?.Deserialize<InspectResult>(Contract.Json);
                return new ReviewItem(r.Version.Id, r.Name, r.Version.Number, r.Space, r.Version.Size, r.Version.Level, r.Version.Reason, r.By,
                    r.Version.CreatedAt, r.Mine, found?.Antivirus, found?.Method,
                    r.Version.Appeal is null ? null : found?.Reason, r.Version.Appeal, r.Version.Appeal is null ? null : found?.Fields);
            }).ToList();
        }).RequireDuty(Duty.Security);
        app.MapPost("/api/versions/{id:guid}/clearance", async (Guid id, ReviewInput input, InspectionOutcome outcome, HttpContext http) =>
        {
            await outcome.Reviewed(http.PersonId(), id, input.Approve, input.Note);
            return Results.NoContent();
        }).RequireDuty(Duty.Security);

        app.MapPost("/api/versions/{id:guid}/appeal", async (Guid id, AppealInput input, InspectionOutcome outcome, HttpContext http) =>
        {
            await outcome.Appeal(http.PersonId(), id, input.Note);
            return Results.NoContent();
        });

        app.MapGet("/api/documents/{id:guid}/events", async (Guid id, TraceDb db, AccessPolicy access, HttpContext http) =>
        {
            var document = await access.Demand(http.PersonId(), id, DocAction.Share);
            var versions = await access.Versions(http.PersonId(), document, (await access.RoleOn(http.PersonId(), id))!.Value);
            return await Events(db, db.AuditEvents.Where(e => e.DocumentId == id && (e.VersionId == null || versions.Any(v => v.Id == e.VersionId))), 200);
        });
        app.MapGet("/api/audit", async (TraceDb db, DateTimeOffset? from, DateTimeOffset? to, Guid? actor, string? cursor) =>
        {
            var events = db.AuditEvents.AsQueryable();
            if (from?.ToUniversalTime() is { } start) events = events.Where(e => e.At >= start);
            if (to?.ToUniversalTime() is { } end) events = events.Where(e => e.At < end);
            if (actor is not null) events = events.Where(e => e.ActorId == actor);
            if (!string.IsNullOrEmpty(cursor))
            {
                if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var before)) throw BadCursor();
                events = events.Where(e => e.Id < before);
            }
            var rows = await Events(db, events, PageSize + 1);
            return new Page<EventView>([.. rows.Take(PageSize)], rows.Count > PageSize ? rows[PageSize - 1].Id.ToString(CultureInfo.InvariantCulture) : null);
        }).RequireDuty(Duty.Audit);
    }

    static Fault BadCursor() => new("bad_cursor", "清單位置已失效，請重新整理頁面。", 422);

    static async Task<Page<DocumentItem>> List(TraceDb db, AccessPolicy access, HttpContext http, Guid? spaceId, Guid? folderId, string? q, string? cursor, ListScope scope = ListScope.All)
    {
        var me = http.PersonId();
        var documents = await (scope == ListScope.Trash ? access.Restorable(me) : access.Visible(me));
        if (scope == ListScope.Shared)
        {
            var held = access.Held(me);
            documents = documents.Where(d => held.Any(g => g.DocumentId == d.Id));
        }
        if (spaceId is not null) documents = documents.Where(d => d.SpaceId == spaceId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var like = Like.Contains(q);
            documents = documents.Where(d => EF.Functions.ILike(d.Name, like, "\\"));
        }
        else if (spaceId is not null && scope == ListScope.All) documents = documents.Where(d => d.FolderId == folderId);
        if (!string.IsNullOrEmpty(cursor))
        {
            if (cursor.Split('_') is not [var ticks, var last] || !long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                || at > DateTimeOffset.MaxValue.Ticks || !Guid.TryParse(last, out var id)) throw BadCursor();
            var time = new DateTimeOffset(at, TimeSpan.Zero);
            documents = documents.Where(d => EF.Functions.LessThan(ValueTuple.Create(d.UpdatedAt, d.Id), ValueTuple.Create(time, id)));
        }
        var rows = await documents.OrderByDescending(d => d.UpdatedAt).ThenByDescending(d => d.Id).Take(PageSize + 1)
            .Select(d => new DocumentItem(d.Id, d.Name, d.SpaceId, db.Spaces.Where(s => s.Id == d.SpaceId).Select(s => s.Name).First(), d.FolderId, d.Level, d.CurrentVersion,
                d.UpdatedAt, db.People.Where(p => p.Id == d.ResponsibleId).Select(p => p.Name).First(),
                db.Versions.Where(v => v.DocumentId == d.Id).OrderByDescending(v => v.Number)
                    .Select(v => v.Safety != Safety.Available && (v.UploadedById == me || d.ResponsibleId == me || db.VersionEditors.Any(e => e.VersionId == v.Id && e.PersonId == me)) ? (Safety?)v.Safety : null).FirstOrDefault(),
                d.DeletedAt))
            .ToListAsync(http.RequestAborted);
        var next = rows.Count > PageSize ? string.Create(CultureInfo.InvariantCulture, $"{rows[PageSize - 1].UpdatedAt.UtcTicks}_{rows[PageSize - 1].Id:n}") : null;
        return new([.. rows.Take(PageSize)], next);
    }

    static async Task<DocumentView> View(TraceDb db, AccessPolicy access, ApprovalService approvals, CheckOutService checkOuts, EditingService editing, OrganizationCalendar calendar, ExternalSettings external, LevelPolicies policies, Actor actor, Guid id)
    {
        var (me, now) = (actor.Id, calendar.Now);
        var d = await access.Demand(me, id, DocAction.Read);
        var role = (await access.RoleOn(me, id))!.Value;
        // Before the versions: work that ends in between must show up as one or the other, never as neither.
        var work = role >= SpaceRole.Editor ? await editing.Current(me, id) : null;
        var cases = (role >= SpaceRole.Editor ? db.Approvals : access.Cases(me)).Where(a => a.DocumentId == id && a.Kind == ApprovalKind.Publish);
        var appealable = InspectionOutcome.Appealable(db, now).Where(v => v.DocumentId == id && v.UploadedById == me && role >= SpaceRole.Editor);
        var versions = await (await access.Versions(me, d, role)).OrderByDescending(v => v.Number)
            .Select(v => new VersionView(v.Id, v.Number, v.Size, v.Sha256, v.Level, v.Safety, v.Reason, v.ReviewNote,
                v.PreviewPages > 0 ? PreviewState.Ready
                    : db.Jobs.Any(j => j.VersionId == v.Id && j.Kind == JobKind.Preview && (j.State == JobState.Waiting || j.State == JobState.Running)) ? PreviewState.Rendering
                    : PreviewState.None,
                v.PreviewPages, v.PreviewNotice, db.People.Where(p => p.Id == v.UploadedById).Select(p => p.Name).First(), v.CreatedAt, v.Stage, v.EffectiveOn, v.RetiredOn,
                cases.Where(a => a.VersionId == v.Id).OrderByDescending(a => a.Id).Select(a => (Guid?)a.Id).FirstOrDefault(),
                db.Renditions.Where(r => r.VersionId == v.Id && r.SignedAt != null).Select(r => r.SignedAt).FirstOrDefault(),
                db.DownloadPasses.Where(p => p.VersionId == v.Id && p.PersonId == me && p.UsedAt == null && p.Until > now).Max(p => (DateTimeOffset?)p.Until),
                db.VersionEditors.Where(e => e.VersionId == v.Id).Join(db.People, e => e.PersonId, p => p.Id, (e, p) => p.Name).ToList(),
                db.Renditions.Any(r => r.VersionId == v.Id && r.LongTermAt != null),
                appealable.Where(a => a.Id == v.Id).Select(a => a.AppealUntil).FirstOrDefault())).ToListAsync();
        var type = await db.DocumentTypes.Where(t => t.Id == d.TypeId).Select(t => new TypeRef(t.Id, t.Name, t.Signature)).SingleOrDefaultAsync();
        var rule = role >= SpaceRole.Editor ? await db.DocumentTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == d.TypeId) : null;
        var all = role >= SpaceRole.Editor ? await db.Versions.AsNoTracking().Where(v => v.DocumentId == id).ToListAsync() : [];
        var effective = type is null ? null : await access.InForce(id).MaxAsync(v => (int?)v.Number);
        var opens = await (await access.Shown(me)).Where(s => s.DocumentId == id).Select(s => (Guid?)s.VersionId).SingleOrDefaultAsync();
        var current = versions.FirstOrDefault(v => v.Id == opens)?.Number ?? d.CurrentVersion;
        // A draft can be more sensitive than the document, which keeps the level of the version in force.
        var level = LevelRules.Highest(d.Level, versions.FirstOrDefault(v => v.Number == current)?.Level);
        return new(d.Id, d.Name, d.SpaceId, await db.Spaces.Where(s => s.Id == d.SpaceId).Select(s => s.Name).SingleAsync(), d.FolderId, level, current,
            await db.People.Where(p => p.Id == d.ResponsibleId).Select(p => new PersonRef(p.Id, p.Name)).SingleAsync(),
            d.CreatedAt, d.UpdatedAt, d.Revision, await policies.Download(level), [.. AccessPolicy.Actions(role, d, await access.OnlyDeciding(me, id)),
                .. external.On && role >= SpaceRole.Editor && d.CurrentVersion is not null && d.Level <= Level.L3 ? ["shareExternal"] : Array.Empty<string>(),
                .. role >= SpaceRole.Editor && versions.FirstOrDefault(v => v.Number == d.CurrentVersion) is { } newest && await editing.Offered(d.Name, LevelRules.Highest(d.Level, newest.Level), newest.Size) ? ["editOnline"] : Array.Empty<string>()], versions, type, effective, type is null ? null : await Primary(),
            role >= SpaceRole.Editor && await checkOuts.Current(id) is { } held
                ? new(await db.People.Where(p => p.Id == held.PersonId).Select(p => new PersonRef(p.Id, p.Name)).SingleAsync(), held.Until, held.PersonId == me) : null,
            work, role >= SpaceRole.Editor && await db.Versions.Where(v => v.DocumentId == id).AnyAsync(Lifecycle.Uninspected),
            d.ArchivedAt, d.NextReviewOn, Retention.Until(rule, all), role >= SpaceRole.Editor ? Retention.Why(rule, all) : null,
            role >= SpaceRole.Editor && await Retention.Held(db).ContainsAsync(id));

        async Task<string?> Primary()
        {
            var open = await access.Deciding(me).Where(a => a.DocumentId == id && a.Kind == ApprovalKind.Publish).Select(a => (Guid?)a.Id).FirstOrDefaultAsync();
            if (open is not null && (await approvals.Actions(actor, await approvals.Find(me, open.Value))).Contains("approve")) return "sign";
            if (await access.Signing(me).AnyAsync(a => a.DocumentId == id)) return "sign";
            // While a newer upload is being inspected there is nothing to submit yet.
            // A refused one is out of the race.
            if (role < SpaceRole.Editor || d.ArchivedAt is not null || versions.FirstOrDefault(v => v.Safety != Safety.Blocked) is not { Safety: Safety.Available } latest
                || await db.Versions.AnyAsync(v => v.DocumentId == id && v.Number > latest.Number && v.Safety != Safety.Blocked)) return null;
            return latest.Stage switch { Stage.Draft => work is null ? "submit" : null, Stage.Effective or Stage.Retired => "revise", _ => null };
        }
    }

    internal static async Task<List<EventView>> Events(TraceDb db, IQueryable<AuditEvent> events, int limit)
    {
        var rows = await events.OrderByDescending(e => e.Id).Take(limit).Select(e => new
        {
            Event = e,
            Actor = db.People.Where(p => p.Id == e.ActorId).Select(p => p.Name).FirstOrDefault(),
            Document = db.Documents.Where(d => d.Id == e.DocumentId).Select(d => d.Name).FirstOrDefault(),
            Version = db.Versions.Where(v => v.Id == e.VersionId).Select(v => (int?)v.Number).FirstOrDefault(),
        }).AsNoTracking().ToListAsync();
        return [.. rows.Select(r => new EventView(r.Event.Id, r.Event.At, r.Actor, r.Event.Action, r.Event.Result, r.Event.DocumentId, r.Document, r.Version, r.Event.Detail?.RootElement))];
    }
}
