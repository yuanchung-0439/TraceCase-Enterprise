using System.Net.Http;
using System.Security.Cryptography;
using Amazon.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Documents;
using TraceCase.Core.Discussion;
using TraceCase.Core.Editing;
using TraceCase.Core.Governance;
using TraceCase.Core.Notices;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Core.Jobs;

/// <summary>The steps that move bytes without reading their meaning, so they stay in C#.</summary>
public sealed class JobRunner(TraceDb db, JobQueue jobs, InspectionOutcome outcome, SealOutcome seals, Relocation relocation, Destruction destruction, ObjectStore objects, RequestInfo request,
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<JobRunner> log)
{
    /// <summary>False when nothing was ready.</summary>
    public async Task<bool> RunOne(CancellationToken stop)
    {
        if (await outcome.CloseAbandoned()) return true;
        if (await jobs.Claim([JobKind.Finalize, JobKind.Release, JobKind.Sign, JobKind.Relocate, JobKind.Destroy, JobKind.Stamp], TimeSpan.Zero, stop) is not { } claimed) return false;
        request.Id = "job:" + claimed.Id;
        var lease = claimed.Lease!.Value;
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var beating = KeepAlive(claimed.Id, lease, lost);
        try
        {
            var version = (await jobs.Check(claimed.Id, lease)).Version;
            if (claimed.Kind == JobKind.Sign) await seals.Sign(claimed.Id, lease, lost.Token);
            else if (claimed.Kind == JobKind.Stamp) await seals.Stamp(claimed.Id, lease, lost.Token);
            else if (claimed.Kind == JobKind.Relocate) await relocation.Run(claimed.Id, lease, lost.Token);
            else if (claimed.Kind == JobKind.Destroy) await destruction.Run(claimed.Id, lease, lost.Token);
            else if (claimed.Kind == JobKind.Finalize)
                await outcome.Hashed(claimed.Id, lease, await Hash(Zone.Q, version.ObjectKey!, lost.Token));
            else
            {
                var (zone, key) = (ObjectStore.ZoneOf(version.Level!.Value), $"versions/{version.Id:n}");
                string copied;
                await using (var source = await objects.Open(Zone.Q, version.ObjectKey!, lost.Token))
                    (copied, _) = await objects.Write(zone, key, source, lost.Token);
                // Reads the copy back, because only what was stored matters.
                if (copied != version.Sha256 || await Hash(zone, key, lost.Token) != version.Sha256)
                {
                    await objects.Delete(zone, key);
                    log.LogError("Version {Version} does not match its recorded SHA-256", version.Id);
                    await outcome.Fail(claimed.Id, lease, "integrity", true);
                }
                else await outcome.Released(claimed.Id, lease, key);
            }
        }
        catch (Fault fault) when (fault.Code == "lease_lost") { log.LogWarning("Lost the lease of job {Job}", claimed.Id); }
        catch (OperationCanceledException) when (lost.IsCancellationRequested) { stop.ThrowIfCancellationRequested(); }
        catch (Exception e)
        {
            log.LogError(e, "Job {Job} failed", claimed.Id);
            var outage = e is AmazonServiceException or HttpRequestException or IOException;
            await using var scope = scopes.CreateAsyncScope(); // This context may hold half-made changes.
            await scope.ServiceProvider.GetRequiredService<InspectionOutcome>().Fail(claimed.Id, lease, outage ? InspectionOutcome.Outage : (e as SealRefused)?.Code ?? (e is InvalidDataException ? "integrity" : "error"), e is not SealRefused);
        }
        finally
        {
            await lost.CancelAsync();
            await beating;
        }
        return true;
    }

    async Task<string> Hash(Zone zone, string key, CancellationToken stop)
    {
        await using var content = await objects.Open(zone, key, stop);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, stop));
    }

    async Task KeepAlive(Guid id, Guid lease, CancellationTokenSource lost)
    {
        try
        {
            while (true)
            {
                await Task.Delay(JobQueue.LeaseTime / 4, lost.Token);
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<JobQueue>().Beat(id, lease);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            log.LogWarning(e, "Stopped job {Job} because its lease could not be extended", id);
            await lost.CancelAsync();
        }
    }

    /// <summary>Removes uploads nobody finished within a day, blocked files nobody appealed for, and expired sign-in records. One node at a time.</summary>
    public async Task CleanUp()
    {
        var day = clock.GetUtcNow().AddDays(-1);
        await using var tx = await db.Database.BeginTransactionAsync();
        if (!(await db.Database.SqlQuery<bool>($"""select pg_try_advisory_xact_lock({Locks.CleanUp}) as "Value" """).ToListAsync()).Single()) return;
        var stale = await db.Uploads.FromSql($"select * from uploads where version_id is null and created_at < {day} limit 500 for update skip locked").ToListAsync();
        foreach (var upload in stale)
        {
            await objects.Abort(Zone.Q, upload.Key, upload.StorageId);
            await objects.Delete(Zone.Q, upload.Key);
            db.Uploads.Remove(upload);
        }
        // An hour late, so that an appeal at the last second never loses its file. A legal hold keeps it.
        var over = clock.GetUtcNow().AddHours(-1);
        foreach (var version in await db.Versions.Where(v => v.Safety == Safety.Blocked && v.AppealUntil < over && !Governance.Retention.Held(db).Contains(v.DocumentId)).Take(500).ToListAsync())
        {
            if (version.ObjectKey is { } key) await objects.Delete(Zone.Q, key);
            (version.ObjectKey, version.AppealUntil) = (null, null);
        }
        await db.SaveChangesAsync();
        await db.Sessions.Where(s => s.CreatedAt < day).ExecuteDeleteAsync();
        await db.EditSeats.Where(s => s.Until < day && db.EditSessions.Any(e => e.Id == s.SessionId && e.State == EditState.Done)).ExecuteDeleteAsync();
        await db.SignInAttempts.Where(a => a.Until < day).ExecuteDeleteAsync();
        await tx.CommitAsync();
    }
}

public sealed class InternalRunner(IServiceScopeFactory scopes, ILogger<InternalRunner> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stop) => Task.WhenAll(Loop(stop), Loop(stop),
        Every<JobRunner>(TimeSpan.FromHours(1), r => r.CleanUp(), stop),
        Every<Overdue>(TimeSpan.FromMinutes(1), o => o.Run(stop), stop),
        Every<Publishing>(TimeSpan.FromMinutes(1), p => p.TakeEffect(stop), stop),
        Every<LongTerm>(TimeSpan.FromMinutes(1), l => l.Plan(stop), stop),
        Every<EditingService>(TimeSpan.FromSeconds(15), e => e.Tidy(stop), stop),
        Every<CommentService>(TimeSpan.FromMinutes(1), c => c.Remind(stop), stop),
        Every<Reviews>(TimeSpan.FromHours(1), r => r.Remind(stop), stop),
        Every<AuditChain>(TimeSpan.FromMinutes(1), c => c.Extend(stop), stop),
        Every<AuditChain>(TimeSpan.FromHours(1), c => c.Seal(stop), stop),
        Every<AuditExport>(TimeSpan.FromMinutes(1), e => e.Push(stop), stop),
        Every<Security.Alerts>(TimeSpan.FromMinutes(1), a => a.Run(stop), stop),
        Every<MailOutbox>(TimeSpan.FromMinutes(1), m => m.Run(stop), stop));

    async Task Loop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var busy = false;
            await Guard<JobRunner>(async runner => busy = await runner.RunOne(stop), stop);
            if (!busy) await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    async Task Every<T>(TimeSpan pause, Func<T, Task> work, CancellationToken stop) where T : notnull
    {
        while (!stop.IsCancellationRequested)
        {
            await Guard(work, stop);
            await Task.Delay(pause, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>A database outage must not stop the loop for good.</summary>
    async Task Guard<T>(Func<T, Task> work, CancellationToken stop) where T : notnull
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider.GetRequiredService<T>());
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { log.LogError(e, "Background step failed"); }
    }
}
