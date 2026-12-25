using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;

namespace TraceCase.Core.Approvals;

/// <summary>
/// Reminds signers, then their managers, and reports cases nobody can finish. What was sent is stored on the case,
/// so running late, twice or on two servers changes nothing.
/// </summary>
public sealed class Overdue(TraceDb db, RouteResolver routes, Notifier notices, OrganizationCalendar calendar)
{
    public async Task Run(CancellationToken stop = default)
    {
        var now = calendar.Now;
        var ids = await db.Approvals.Where(a => a.State == ApprovalState.Open
                && (a.DueAt < now && (a.RemindedAt == null || a.EscalatedAt == null)
                    || a.StuckAt == null && a.Steps.Any(s => s.Order == a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && db.People.Any(p => p.Id == x.PersonId && !p.Active)))))
            .OrderBy(a => a.DueAt).Select(a => a.Id).Take(200).ToListAsync(stop);
        foreach (var id in ids) await Visit(id, stop);
    }

    async Task Visit(Guid id, CancellationToken stop)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        // Someone is working on it, or the other server is here already. The next round comes in a minute.
        var free = await db.Database.SqlQuery<int>($"""
            select 1 as "Value" from documents where id = (select document_id from approvals where id = {id}) for update skip locked
            """).ToListAsync(stop);
        if (free.Count == 0) return;
        var approval = await ApprovalService.Whole(db.Approvals.Where(a => a.Id == id)).SingleAsync(stop);
        if (approval.State != ApprovalState.Open) return;
        var step = approval.Current;
        var waiting = step.Active.Where(s => !step.Approved(s)).Select(s => s.PersonId).ToList();

        if (approval.RemindedAt is null && approval.DueAt < calendar.Now)
        {
            foreach (var person in waiting) notices.Tell(person, NoticeKind.Overdue, id);
            approval.RemindedAt = calendar.Now;
        }
        if (approval.EscalatedAt is null && approval.DueAt is { } due && calendar.Due(1, due) < calendar.Now)
        {
            var above = await notices.With(Duty.Records);
            foreach (var person in waiting) above.AddRange(await routes.ManagersOf(person));
            foreach (var person in above.Distinct().Except(waiting)) notices.Tell(person, NoticeKind.Overdue, id);
            approval.EscalatedAt = calendar.Now;
        }
        if (approval.StuckAt is null)
        {
            var active = await db.People.Where(p => waiting.Contains(p.Id) && p.Active).Select(p => p.Id).ToListAsync(stop);
            if (step.Stuck(active))
            {
                foreach (var person in await notices.With(Duty.Records)) notices.Tell(person, NoticeKind.Stuck, id);
                approval.StuckAt = calendar.Now;
            }
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
    }
}
