using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;

namespace TraceCase.Core.Governance;

public enum ReviewTold { Nothing, Due, Overdue }

/// <summary>Someone regularly confirms that a document in force is still right.</summary>
public sealed class Reviews(TraceDb db, AccessPolicy access, RouteResolver routes, Notifier notices, AuditLog audit, OrganizationCalendar calendar)
{
    public const int DaysBefore = 30;

    /// <summary>Counts from the day it came into force or was last confirmed. Null for both means it is not in force.</summary>
    public static async Task Plan(TraceDb db, Document document, DateOnly? effective)
    {
        var months = effective is null ? null : await db.DocumentTypes.Where(t => t.Id == document.TypeId).Select(t => t.ReviewMonths).SingleOrDefaultAsync();
        var from = document.ReviewedOn > effective ? document.ReviewedOn : effective;
        var next = months is { } every ? from!.Value.AddMonths(every) : (DateOnly?)null;
        if (next != document.NextReviewOn) (document.NextReviewOn, document.ReviewTold) = (next, ReviewTold.Nothing);
    }

    /// <summary>Same rule as <see cref="Plan"/>, for every document of a type whose cycle changed.</summary>
    public static Task PlanAll(TraceDb db, Guid type) => db.Database.ExecuteSqlAsync($"""
        update documents d set next_review_on = n.next, review_told = 0
        from (select d.id, (greatest(max(v.effective_on), d.reviewed_on) + make_interval(months => t.review_months))::date as next
              from documents d join document_types t on t.id = d.type_id join versions v on v.document_id = d.id and v.stage = {(int)Stage.Effective}
              where t.id = {type} and d.destroyed_at is null group by d.id, t.review_months) n
        where d.id = n.id and d.next_review_on is distinct from n.next
        """);

    public async Task Confirm(Guid actor, Guid id, string note)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {id} for update");
        var document = await access.Demand(actor, id, DocAction.Read);
        if (document.ResponsibleId != actor) await access.Demand(actor, id, DocAction.Manage);
        note = Organization.Text(note, "複審說明", 500, lines: true);
        if (document.NextReviewOn is not { } was) throw new Fault("no_review", "這份文件目前不需要複審。");
        document.ReviewedOn = calendar.Today;
        await Plan(db, document, await access.InForce(id).MaxAsync(v => v.EffectiveOn));
        audit.Append(new(actor, "document.review", "ok", document.SpaceId, id, Detail: new { note, was, next = document.NextReviewOn }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>What was told is stored on the document, so running late, twice or on two servers changes nothing.</summary>
    public async Task Remind(CancellationToken stop = default)
    {
        var today = calendar.Today;
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        var due = await db.Documents.FromSql($"""
            select *, xmin from documents where deleted_at is null and destroyed_at is null
                and (next_review_on <= {today} and review_told < 2 or next_review_on <= {today.AddDays(DaysBefore)} and review_told < 1)
            order by next_review_on limit 200 for update skip locked
            """).ToListAsync(stop);
        foreach (var document in due)
        {
            var late = document.NextReviewOn <= today;
            document.ReviewTold = late ? ReviewTold.Overdue : ReviewTold.Due;
            foreach (var person in await Answering(document)) notices.Tell(person, late ? NoticeKind.ReviewOverdue : NoticeKind.ReviewDue, documentId: document.Id);
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
    }

    /// <summary>The responsible person, or whoever is above them when they left or can no longer open it.</summary>
    async Task<List<Guid>> Answering(Document document)
    {
        if (await access.RoleOn(document.ResponsibleId, document.Id) is not null) return [document.ResponsibleId];
        var managers = await routes.ManagersOf(document.ResponsibleId);
        return managers.Count > 0 ? managers : await notices.With(Duty.Records);
    }
}
