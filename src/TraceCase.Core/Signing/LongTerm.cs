using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Jobs;

namespace TraceCase.Core.Signing;

/// <summary>
/// Adds to every signed file what proves the signature after its certificate has expired. Done soon after signing,
/// because afterwards nobody can show any more that the certificate was good. Until it works it is tried once a day.
/// </summary>
public sealed class LongTerm(TraceDb db, JobQueue jobs, TimeProvider clock)
{
    public async Task Plan(CancellationToken stop = default)
    {
        var (now, yesterday) = (clock.GetUtcNow(), clock.GetUtcNow().AddDays(-1));
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        var due = await db.Renditions.FromSql($"""
            select r.* from renditions r join approvals a on a.id = r.approval_id join documents d on d.id = a.document_id
            where r.signed_at is not null and r.long_term_at is null and (r.tried_at is null or r.tried_at < {yesterday})
                and a.state = {(int)ApprovalState.Done} and d.destroyed_at is null
            order by r.id limit 50 for update of r skip locked
            """).ToListAsync(stop);
        foreach (var file in due)
        {
            file.TriedAt = now;
            jobs.Add(JobKind.Extend, file.VersionId, file.ApprovalId);
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
    }
}
