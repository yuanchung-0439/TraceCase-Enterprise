using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;
using TraceCase.Core.Spaces;

namespace TraceCase.Api.Endpoints;

/// <summary>What records staff see of a document they may not open: facts about it, never what is in it.</summary>
public sealed record RecordItem(Guid Id, string Name, string SpaceName, string? Type, string ResponsibleName, DateOnly? RetainUntil, Keeping Keeping, bool Held, DateTimeOffset? ArchivedAt, DateTimeOffset? DeletedAt);
public sealed record HoldView(Guid Id, string Name, string Reason, string CreatedBy, DateTimeOffset At, DateTimeOffset? ReleasedAt, string? ReleasedBy, string? ReleaseNote, int Documents);
public sealed record DueReview(Guid Id, string Name, DateOnly NextReviewOn);
/// <summary>SpaceName is null for the personal space. Documents holds the first 200 of Count.</summary>
public sealed record HandoverView(Guid Id, HandoverKind Kind, PersonRef Person, string? Department, DateTimeOffset CreatedAt, int Count, IReadOnlyList<LeftDocument> Documents);
public sealed record LeftDocument(Guid Id, string Name, string? SpaceName);
public sealed record SuccessorInput(Guid SuccessorId);
public sealed record NoteInput(string Note);
public sealed record CertificateView(Guid ApprovalId, string Name, string? Type, string SpaceName, string Reason, string RequestedBy, IReadOnlyList<string> ApprovedBy, DateTimeOffset At, string Backups, JsonElement Versions);

static class GovernanceEndpoints
{
    const int PageSize = 50;

    public static void MapGovernance(this IEndpointRouteBuilder app)
    {
        foreach (var (verb, archived) in new[] { ("archive", true), ("unarchive", false) })
            app.MapPost($"/api/documents/{{id:guid}}/{verb}", async (Guid id, Archiving archiving, HttpContext http) =>
            {
                await archiving.Set(http.PersonId(), id, archived);
                return Results.NoContent();
            });

        app.MapPost("/api/documents/{id:guid}/review", async (Guid id, NoteInput input, Reviews reviews, HttpContext http) =>
        {
            await reviews.Confirm(http.PersonId(), id, input.Note);
            return Results.NoContent();
        });
        app.MapGet("/api/reviews/due", async (AccessPolicy access, OrganizationCalendar calendar, HttpContext http) =>
        {
            var (me, soon) = (http.PersonId(), calendar.Today.AddDays(Reviews.DaysBefore));
            return await (await access.Visible(me)).Where(d => d.ResponsibleId == me && d.NextReviewOn <= soon).OrderBy(d => d.NextReviewOn).Take(200)
                .Select(d => new DueReview(d.Id, d.Name, d.NextReviewOn!.Value)).ToListAsync();
        });

        app.MapGet("/api/handovers", async (Handovers handovers, TraceDb db, HttpContext http) =>
        {
            List<HandoverView> open = [];
            foreach (var h in await handovers.For(http.PersonId()))
            {
                var documents = handovers.Documents(h);
                open.Add(new(h.Id, h.Kind, await db.People.Where(p => p.Id == h.PersonId).Select(p => new PersonRef(p.Id, p.Name)).SingleAsync(),
                    await db.Departments.Where(d => d.Id == h.DepartmentId).Select(d => d.Name).SingleOrDefaultAsync(), h.CreatedAt, await documents.CountAsync(),
                    await documents.OrderBy(d => d.Name).ThenBy(d => d.Id).Take(200).Select(d => new LeftDocument(d.Id, d.Name, db.Spaces.Where(s => s.Id == d.SpaceId).Select(s => s.OwnerId == null ? s.Name : null).First())).ToListAsync()));
            }
            return open;
        });
        app.MapPost("/api/handovers/{id:guid}", async (Guid id, SuccessorInput input, Handovers handovers, HttpContext http) =>
        {
            await handovers.Assign(http.PersonId(), id, input.SuccessorId);
            return Results.NoContent();
        });

        // The newest version stands for the document. The case is about all of them.
        app.MapPost("/api/documents/{id:guid}/destroy", async (Guid id, NoteInput input, ApprovalService approvals, AccessPolicy access, TraceDb db, HttpContext http) =>
        {
            await access.DemandEnding(http.PersonId(), id);
            var version = await db.Versions.Where(v => v.DocumentId == id).OrderByDescending(v => v.Number).Select(v => v.Id).FirstAsync();
            return new Submitted((await approvals.Submit(http.PersonId(), new(ApprovalKind.Destroy, version, input.Note))).Id);
        });
        app.MapGet("/api/approvals/{id:guid}/certificate", async (Guid id, ApprovalService approvals, TraceDb db, HttpContext http) =>
        {
            await approvals.Find(http.PersonId(), id);
            return (await Certificates(db, db.DestructionCertificates.Where(c => c.ApprovalId == id))).SingleOrDefault() ?? throw AccessPolicy.Missing();
        });

        var records = app.MapGroup("/api/records").RequireDuty(Duty.Records);
        records.MapGet("/documents", async (TraceDb db, string? q, Guid? holdId, string? cursor) =>
        {
            var documents = db.Documents.Where(d => d.DestroyedAt == null);
            if (holdId is not null) documents = documents.Where(d => db.HeldDocuments.Any(h => h.HoldId == holdId && h.DocumentId == d.Id));
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = Like.Contains(q);
                documents = documents.Where(d => EF.Functions.ILike(d.Name, like, "\\"));
            }
            if (Guid.TryParse(cursor, out var after)) documents = documents.Where(d => d.Id < after);
            return await Items(db, documents);
        });
        // shortcut: the newest 200; page it once a company destroys more than that between two looks.
        records.MapGet("/certificates", (TraceDb db) => Certificates(db, db.DestructionCertificates));
        records.MapGet("/holds", (TraceDb db) => Holds(db, db.LegalHolds));
        records.MapPost("/holds", async (HoldInput input, HoldService holds, TraceDb db, HttpContext http) =>
        {
            var hold = await holds.Place(http.PersonId(), input);
            return (await Holds(db, db.LegalHolds.Where(h => h.Id == hold.Id))).Single();
        });
        records.MapPost("/holds/{id:guid}/documents", async (Guid id, HeldInput input, HoldService holds, HttpContext http) =>
        {
            await holds.Add(http.PersonId(), id, input.DocumentIds);
            return Results.NoContent();
        });
        records.MapPost("/holds/{id:guid}/release", async (Guid id, NoteInput input, HoldService holds, HttpContext http) =>
        {
            await holds.Release(http.PersonId(), id, input.Note);
            return Results.NoContent();
        });
    }

    static async Task<Page<RecordItem>> Items(TraceDb db, IQueryable<Document> documents)
    {
        var held = Retention.Held(db);
        var rows = await documents.OrderByDescending(d => d.Id).Take(PageSize + 1).AsNoTracking().Select(d => new
        {
            Document = d, Held = held.Contains(d.Id), Type = db.DocumentTypes.FirstOrDefault(t => t.Id == d.TypeId),
            Space = db.Spaces.Where(s => s.Id == d.SpaceId).Select(s => s.Kind == SpaceKind.Personal ? db.People.Where(o => o.Id == s.OwnerId).Select(o => o.Name).First() + "的個人空間" : s.Name).First(), By = db.People.Where(p => p.Id == d.ResponsibleId).Select(p => p.Name).First(),
        }).ToListAsync();
        var shown = rows.Take(PageSize).ToList();
        var ids = shown.Select(r => r.Document.Id).ToList();
        var versions = (await db.Versions.AsNoTracking().Where(v => ids.Contains(v.DocumentId)).ToListAsync()).ToLookup(v => v.DocumentId);
        return new([.. shown.Select(r => new RecordItem(r.Document.Id, r.Document.Name, r.Space, r.Type?.Name, r.By, Retention.Until(r.Type, versions[r.Document.Id]), Retention.Why(r.Type, [.. versions[r.Document.Id]]),
            r.Held, r.Document.ArchivedAt, r.Document.DeletedAt))], rows.Count > PageSize ? shown[^1].Document.Id.ToString() : null);
    }

    static async Task<List<CertificateView>> Certificates(TraceDb db, IQueryable<DestructionCertificate> certificates)
    {
        var rows = await certificates.OrderByDescending(c => c.Id).Take(200).AsNoTracking().Select(c => new
        {
            Certificate = c, By = db.People.Where(p => db.Approvals.Any(a => a.Id == c.ApprovalId && a.RequesterId == p.Id)).Select(p => p.Name).First(),
            Approved = db.Decisions.Where(d => d.Verdict == Verdict.Approved && db.Approvals.Any(a => a.Id == c.ApprovalId && a.Steps.Any(s => s.Round == d.Round && s.Seats.Any(x => x.Id == d.SeatId))))
                .OrderBy(d => d.At).Join(db.People, d => d.PersonId, p => p.Id, (d, p) => p.Name).ToList(),
        }).ToListAsync();
        return [.. rows.Select(r => new CertificateView(r.Certificate.ApprovalId, r.Certificate.Name, r.Certificate.Type, r.Certificate.SpaceName, r.Certificate.Reason, r.By, r.Approved, r.Certificate.At,
            $"備份中的副本會在 {r.Certificate.BackupsUntil:yyyy-MM-dd} 前隨備份週期清除。", r.Certificate.Versions.RootElement))];
    }

    static Task<List<HoldView>> Holds(TraceDb db, IQueryable<LegalHold> holds) => holds.OrderBy(h => h.ReleasedAt != null).ThenByDescending(h => h.Id)
        .Select(h => new HoldView(h.Id, h.Name, h.Reason, db.People.Where(p => p.Id == h.CreatedById).Select(p => p.Name).First(), h.At, h.ReleasedAt,
            db.People.Where(p => p.Id == h.ReleasedById).Select(p => p.Name).FirstOrDefault(), h.ReleaseNote, db.HeldDocuments.Count(x => x.HoldId == h.Id))).ToListAsync();
}
