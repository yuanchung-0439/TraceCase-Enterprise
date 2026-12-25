using Microsoft.EntityFrameworkCore;

namespace TraceCase.Core.Jobs;

/// <summary>
/// A job table in PostgreSQL. A worker holds a job for a short lease; when it dies, the lease runs
/// out and another worker takes over. Only the current lease may report.
/// </summary>
public sealed class JobQueue(TraceDb db, Policy policy, TimeProvider clock)
{
    public static readonly TimeSpan LeaseTime = TimeSpan.FromSeconds(120);
    public const int MaxAttempts = 3;

    /// <summary>Joins the caller's unit of work, so a version never exists without its next step.</summary>
    public void Add(JobKind kind, Guid versionId, Guid? approvalId = null, bool bulk = false) =>
        db.Jobs.Add(new() { Kind = kind, VersionId = versionId, ApprovalId = approvalId, AvailableAt = clock.GetUtcNow(), Bulk = bulk });

    /// <summary>Null when nothing became ready within <paramref name="wait"/>.</summary>
    public async Task<Job?> Claim(JobKind[] kinds, TimeSpan wait, CancellationToken stop = default)
    {
        var deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        var wanted = kinds.Select(k => (int)k).ToArray();
        while (true)
        {
            var (now, lease) = (clock.GetUtcNow(), Guid.NewGuid());
            // The first of each kind, then the first of those. After an import millions wait, too many to sort for every question.
            var job = (await db.Jobs.FromSql($"""
                update jobs set state = {(int)JobState.Running}, attempt = attempt + 1, lease = {lease},
                    lease_until = {now + LeaseTime}, policy_revision = {policy.Revision}
                where id = (
                    select first.id from unnest({wanted}) as k(kind), (values (false), (true)) as b(bulk), lateral (
                        select id, kind, bulk, available_at from jobs j
                        where j.kind = k.kind and j.bulk = b.bulk and j.state in (0, 1) and attempt < {MaxAttempts}
                            and (state = {(int)JobState.Waiting} and available_at <= {now} or state = {(int)JobState.Running} and lease_until <= {now})
                        order by available_at limit 1 for update skip locked) as first
                    order by first.bulk, first.kind = {(int)JobKind.Preview}, first.available_at limit 1)
                returning *
                """).AsNoTracking().ToListAsync(stop)).SingleOrDefault();
            if (job is not null || Environment.TickCount64 >= deadline) return job;
            await Task.Delay(500, stop);
        }
    }

    public async Task Beat(Guid id, Guid lease)
    {
        var until = clock.GetUtcNow() + LeaseTime;
        if (await db.Jobs.Where(j => j.Id == id && j.Lease == lease && j.State == JobState.Running)
                .ExecuteUpdateAsync(j => j.SetProperty(x => x.LeaseUntil, until)) == 0)
            throw Lost();
    }

    public async Task<Job> Check(Guid id, Guid lease) =>
        await db.Jobs.AsNoTracking().Include(j => j.Version).ThenInclude(v => v.Document)
            .SingleOrDefaultAsync(j => j.Id == id && j.Lease == lease && j.State == JobState.Running) ?? throw Lost();

    /// <summary>Locks the job, then its document, for the rest of the caller's transaction.</summary>
    public async Task<Job> Hold(Guid id, Guid lease)
    {
        var job = await db.Jobs.FromSql($"select * from jobs where id = {id} and lease = {lease} and state = {(int)JobState.Running} for update")
            .SingleOrDefaultAsync() ?? throw Lost();
        await LockVersion(job);
        return job;
    }

    /// <summary>A job whose last worker vanished, locked for the caller. Null when there is none.</summary>
    public async Task<Job?> HoldAbandoned()
    {
        var job = await db.Jobs.FromSql($"""
            select * from jobs where state = {(int)JobState.Running} and attempt >= {MaxAttempts} and lease_until <= {clock.GetUtcNow()}
            limit 1 for update skip locked
            """).SingleOrDefaultAsync();
        if (job is not null) await LockVersion(job);
        return job;
    }

    async Task LockVersion(Job job)
    {
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from versions where id = {job.VersionId}) for update");
        await db.Entry(job).Reference(j => j.Version).Query().Include(v => v.Document).LoadAsync();
    }

    static Fault Lost() => new("lease_lost", "這項工作已改由其他程序處理。");
}
