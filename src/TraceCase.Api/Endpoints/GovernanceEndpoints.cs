using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Governance;

namespace TraceCase.Api.Endpoints;

/// <summary>What records staff see of a document they may not open: facts about it, never what is in it.</summary>
public sealed record RecordItem(Guid Id, string Name, string SpaceName, string? Type, string ResponsibleName, DateOnly? RetainUntil, bool Held, DateTimeOffset? ArchivedAt, DateTimeOffset? DeletedAt);
public sealed record HoldView(Guid Id, string Name, string Reason, string CreatedBy, DateTimeOffset At, DateTimeOffset? ReleasedAt, string? ReleasedBy, string? ReleaseNote, int Documents);
public sealed record NoteInput(string Note);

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
            Space = db.Spaces.Where(s => s.Id == d.SpaceId).Select(s => s.Name).First(), By = db.People.Where(p => p.Id == d.ResponsibleId).Select(p => p.Name).First(),
        }).ToListAsync();
        var shown = rows.Take(PageSize).ToList();
        var ids = shown.Select(r => r.Document.Id).ToList();
        var versions = (await db.Versions.AsNoTracking().Where(v => ids.Contains(v.DocumentId)).ToListAsync()).ToLookup(v => v.DocumentId);
        return new([.. shown.Select(r => new RecordItem(r.Document.Id, r.Document.Name, r.Space, r.Type?.Name, r.By, Retention.Until(r.Type, versions[r.Document.Id]),
            r.Held, r.Document.ArchivedAt, r.Document.DeletedAt))], rows.Count > PageSize ? shown[^1].Document.Id.ToString() : null);
    }

    static Task<List<HoldView>> Holds(TraceDb db, IQueryable<LegalHold> holds) => holds.OrderBy(h => h.ReleasedAt != null).ThenByDescending(h => h.Id)
        .Select(h => new HoldView(h.Id, h.Name, h.Reason, db.People.Where(p => p.Id == h.CreatedById).Select(p => p.Name).First(), h.At, h.ReleasedAt,
            db.People.Where(p => p.Id == h.ReleasedById).Select(p => p.Name).FirstOrDefault(), h.ReleaseNote, db.HeldDocuments.Count(x => x.HoldId == h.Id))).ToListAsync();
}
