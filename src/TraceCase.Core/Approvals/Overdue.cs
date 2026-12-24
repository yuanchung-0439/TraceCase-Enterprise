using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;

namespace TraceCase.Core.Approvals;

/// <summary>
/// Reminds signers, then their managers, and reports cases nobody can finish. What was sent is stored on the case,
/// so running late, twice or on two servers changes nothing.
/// </summary>
public sealed class Overdue(TraceDb db, RouteResolver routes, ApprovalService approvals, Notifier notices, OrganizationCalendar calendar)
{
    public async Task Run(CancellationToken stop = default)
    {
        var now = calendar.Now;
        var ids = await db.Approvals.Where(a => a.State == ApprovalState.Open
                && (a.DueAt < now && (a.RemindedAt == null || a.EscalatedAt == null)
                    || a.StuckAt == null && a.Steps.Any(s => s.Order == a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && db.People.Any(p => p.Id == x.PersonId && !p.Active)))))
            .OrderBy(a => a.DueAt).Select(a => a.Id).Take(200).ToListAsync(stop);
        foreach (var id in ids) await Visit(id, stop);
        var left = await db.Approvals.Where(a => a.State == ApprovalState.Signing
                && a.Signatures.Any(s => s.SignedAt == null && !a.Signatures.Any(x => x.SignedAt == null && x.Order < s.Order) && db.People.Any(p => p.Id == s.PersonId && !p.Active)))
            .OrderBy(a => a.Id).Select(a => new { a.Id, a.VersionId }).Take(200).ToListAsync(stop);
        foreach (var gone in left) await SignerLeft(gone.Id, gone.VersionId, stop);
    }

    /// <summary>Nobody else can use that person's card, so an administrator has to end the case.</summary>
    async Task SignerLeft(Guid id, Guid versionId, CancellationToken stop)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from approvals where id = {id}) for update", stop);
        var version = await db.Versions.Include(v => v.Document).SingleAsync(v => v.Id == versionId, stop);
        if (await approvals.Working(id, ApprovalState.Signing) is { NextSigner: { } next } approval && !await db.People.AnyAsync(p => p.Id == next.PersonId && p.Active, stop))
            await approvals.Fail(approval, version, "signer_left");
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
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
