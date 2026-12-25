using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Security;

/// <summary>Reads the audit log every minute for things a person should look at. One case per person and kind for a day, which grows.</summary>
public sealed class Alerts(TraceDb db, SecurityCases cases, LevelPolicies policies, OrganizationCalendar calendar, IConfiguration configuration)
{
    static readonly TimeSpan Window = TimeSpan.FromHours(1), Day = TimeSpan.FromHours(24);
    static readonly DateTimeOffset Started = Process.GetCurrentProcess().StartTime;
    static readonly CaseKind[] Watched = [CaseKind.BulkDownloads, CaseKind.NightDownloads, CaseKind.SignInGuessing];

    public async Task Run(CancellationToken stop = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        if (!(await db.Database.SqlQuery<bool>($"""select pg_try_advisory_xact_lock({Locks.Alerts}) as "Value" """).ToListAsync(stop)).Single()) return;
        var (now, terms) = (calendar.Now, await policies.Current());
        var recent = await db.SecurityCases.Where(c => Watched.Contains(c.Kind) && c.OpenedAt > now - Day).ToListAsync(stop);
        foreach (var open in recent.Where(c => c.State != CaseState.Closed))
        {
            var count = (await Count(open.Kind, open.OpenedAt - Window, terms, open.SubjectId, stop)).SingleOrDefault()?.Count ?? 0;
            if (count > open.Count) (open.Count, open.LastAt) = (count, now);
        }
        foreach (var kind in Watched)
            foreach (var found in await Count(kind, now - Window, terms, null, stop))
            {
                var last = recent.Where(c => c.Kind == kind && c.SubjectId == found.Subject).MaxBy(c => c.OpenedAt);
                if (last is { State: not CaseState.Closed }) continue;
                // What a closed case already judged does not open the next one.
                var count = last?.ClosedAt is { } closed && closed > now - Window ? (await Count(kind, closed, terms, found.Subject, stop)).SingleOrDefault()?.Count ?? 0 : found.Count;
                if (count > Limit(kind)) await cases.Open(kind, found.Subject, count);
            }
        // A server that just started, or was off, needs time for its first backup.
        if (configuration.GetValue<bool>("Backup:Expected") && now - Started > Window && !await db.SecurityCases.AnyAsync(c => c.Kind == CaseKind.BackupLate && c.State != CaseState.Closed, stop)
            && !await db.BackupRuns.AnyAsync(r => r.FinishedAt > now - Window && r.Problem == null, stop))
        {
            var last = await db.BackupRuns.Where(r => r.FinishedAt != null && r.Problem == null).MaxAsync(r => r.FinishedAt, stop);
            var problem = await db.BackupRuns.OrderByDescending(r => r.Id).Select(r => r.Problem).FirstOrDefaultAsync(stop);
            await cases.Open(CaseKind.BackupLate, null, 1, (last is { } at ? $"最近一次成功的備份是 {calendar.At(at):yyyy-MM-dd HH:mm}。" : "還沒有成功備份過。") + (problem is null ? "" : $"\n最近一次的問題：{problem}"));
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);

        int Limit(CaseKind kind) => kind switch { CaseKind.BulkDownloads => terms.BulkDownloads, CaseKind.NightDownloads => 0, _ => SignIn.Attempts - 1 };
    }

    sealed record Found(Guid Subject, int Count);

    Task<List<Found>> Count(CaseKind kind, DateTimeOffset since, PolicyTerms terms, Guid? subject, CancellationToken stop) => db.Database.SqlQuery<Found>($"""
        select actor_id as subject, count(*)::int as count
        from (select actor_id, action, result, detail, extract(hour from at at time zone {calendar.Zone})::int as hour from audit_events
              where at > {since} and actor_id is not null and ({subject}::uuid is null or actor_id = {subject})) e
        where {(int)kind} = {(int)CaseKind.SignInGuessing} and action in ('session.start', 'session.confirm') and result = 'refused'
            or action in ('download.start', 'document.edit') and result = 'ok' and ({(int)kind} = {(int)CaseKind.BulkDownloads}
                or {(int)kind} = {(int)CaseKind.NightDownloads} and detail ->> 'level' in ('L3', 'L4', 'L5')
                    and case when {terms.NightFrom} <= {terms.NightTo} then hour >= {terms.NightFrom} and hour < {terms.NightTo} else hour >= {terms.NightFrom} or hour < {terms.NightTo} end)
        group by actor_id
        """).ToListAsync(stop);
}
