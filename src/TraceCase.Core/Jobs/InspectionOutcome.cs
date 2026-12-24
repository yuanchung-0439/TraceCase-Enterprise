using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Jobs;

/// <summary>The only place that moves a version between safety states. The engine reports facts; this decides.</summary>
public sealed class InspectionOutcome(TraceDb db, JobQueue jobs, ObjectStore objects, Policy policy, SealOutcome seals, AuditLog audit, TimeProvider clock)
{
    public const string Outage = "dependency_unavailable";

    public async Task Hashed(Guid id, Guid lease, string sha256)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        var quarantined = job.Version.ObjectKey!;
        job.State = JobState.Done;
        var matches = job.Version.Sha256 is null || job.Version.Sha256 == sha256;
        if (matches)
        {
            job.Version.Sha256 = sha256;
            jobs.Add(JobKind.Inspect, job.VersionId);
        }
        else Block(job.Version, "hash_mismatch");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        if (!matches) await objects.Delete(Zone.Q, quarantined);
    }

    public async Task Apply(Guid id, Guid lease, InspectResult result)
    {
        if (result is not { Verdict: "ok" or "opaque" or "blocked", Antivirus: "off" or "clean" or "infected" }
            || result.Verdict == "blocked" != result.Reason is not null)
            throw new Fault("bad_result", "檢測結果的內容不一致。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        var version = job.Version;
        var quarantined = version.ObjectKey!;
        if (job.PolicyRevision != policy.Revision)
        {
            job.State = JobState.Done;
            job.Error = "policy_changed";
            jobs.Add(JobKind.Inspect, version.Id);
        }
        else if (policy.RequireAntivirus && result.Antivirus == "off") await Retry(job, Outage, true);
        else
        {
            job.State = JobState.Done;
            version.Findings = JsonSerializer.SerializeToDocument(result, Contract.Json);
            if (result.Verdict == "blocked") Block(version, result.Reason!);
            else
            {
                version.Level = LevelRules.Final(version.Chosen, result.Level, Previous(version));
                if (result.Verdict == "opaque") Ask(version, "opaque");
                else if (version.Level >= policy.Hold) Ask(version, "level_hold");
                else jobs.Add(JobKind.Release, version.Id);
                Log(version, "version.inspect", result.Verdict, new { level = version.Level.ToString(), result.Fields, result.Method, result.Antivirus });
            }
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        // shortcut: a failed delete leaves an unreachable blocked file in quarantine; add a sweep if the bucket grows.
        if (version.Safety == Safety.Blocked) await objects.Delete(Zone.Q, quarantined);
    }

    public async Task Previewed(Guid id, Guid lease, PreviewResult result)
    {
        if (result.Pages is < 0 or > Version.MaxPages) throw new Fault("bad_result", "預覽頁數不正確。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        job.State = JobState.Done;
        (job.Version.PreviewPages, job.Version.PreviewNotice) = (result.Pages, result.Notice);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>Called after the copy in the level's zone was read back and matched.</summary>
    public async Task Released(Guid id, Guid lease, string key)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        var (version, document) = (job.Version, job.Version.Document);
        var quarantined = version.ObjectKey!;
        job.State = JobState.Done;
        if (document.CurrentVersion is not null && version.Level > document.Level)
        {
            var now = clock.GetUtcNow();
            var suspended = await db.Grants.Where(g => g.DocumentId == document.Id && g.SuspendedAt == null)
                .ExecuteUpdateAsync(g => g.SetProperty(x => x.SuspendedAt, now));
            if (suspended > 0) Log(version, "share.suspend", "ok", new { from = document.Level.ToString(), to = version.Level.ToString(), suspended });
        }
        (version.Safety, version.Reason, version.ObjectKey) = (Safety.Available, null, key);
        (document.CurrentVersion, document.Level, document.UpdatedAt) = (version.Number, version.Level!.Value, clock.GetUtcNow());
        // A person cleared this one because the engine could not read it, so there is nothing safe to render.
        if (version.ClearedById is null) jobs.Add(JobKind.Preview, version.Id);
        else version.PreviewNotice = "這個檔案經人工查核後開放，不提供線上預覽。";
        Log(version, "version.release", "ok", new { level = version.Level.ToString(), version.Sha256 });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await objects.Delete(Zone.Q, quarantined);
    }

    /// <summary>A person decides about a file the engine could not judge.</summary>
    public async Task Reviewed(Guid reviewer, Guid versionId, bool approve, string note)
    {
        note = Organization.Text(note, "查核說明", 500, lines: true);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from versions where id = {versionId}) for update");
        var version = await db.Versions.Include(v => v.Document).SingleOrDefaultAsync(v => v.Id == versionId && v.Safety == Safety.NeedsReview)
            ?? throw AccessPolicy.Missing();
        if (version.UploadedById == reviewer) throw new Fault("self_review", "不可查核自己上傳的檔案，請由另一位資安人員處理。", 403);
        if (approve && version.Level == Level.L5)
            throw new Fault("approval_required", "L5 極機密文件需要雙人核准，此功能尚未開放。目前只能退回。", 403);
        var quarantined = version.ObjectKey!;
        version.ReviewNote = note;
        audit.Append(new(reviewer, "version.clear", approve ? "ok" : "rejected", version.Document.SpaceId, version.DocumentId, version.Id, new { note, version.Reason }));
        if (approve)
        {
            (version.Safety, version.Reason, version.ClearedById) = (Safety.Checking, null, reviewer);
            jobs.Add(JobKind.Release, version.Id);
        }
        else Block(version, "rejected");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        if (!approve) await objects.Delete(Zone.Q, quarantined);
    }

    public async Task Fail(Guid id, Guid lease, string code, bool retry)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await Retry(await jobs.Hold(id, lease), code, retry);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>Gives up on one job whose worker crashed on every attempt. False when there is none.</summary>
    public async Task<bool> CloseAbandoned()
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        if (await jobs.HoldAbandoned() is not { } job) return false;
        await Retry(job, "crash", false);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return true;
    }

    async Task Retry(Job job, string code, bool retry)
    {
        var now = clock.GetUtcNow();
        job.Error = code.Length > 100 ? code[..100] : code;
        (job.Lease, job.LeaseUntil) = (null, null);
        if (code == Outage)
        {
            // Not the file's fault, so it never counts against it. Pauses grow from 5 seconds to 5 minutes.
            job.State = JobState.Waiting;
            job.Attempt--;
            job.AvailableAt = now + TimeSpan.FromSeconds(Math.Min(5 << Math.Min(job.Waits, 10), 300));
            job.Waits++;
            await db.Approvals.Where(a => a.Id == job.ApprovalId && (a.State == ApprovalState.Preparing || a.State == ApprovalState.Signing))
                .ExecuteUpdateAsync(a => a.SetProperty(x => x.Problem, Outage));
        }
        else if (retry && job.Attempt < JobQueue.MaxAttempts)
        {
            job.State = JobState.Waiting;
            job.AvailableAt = now + TimeSpan.FromSeconds(5 * job.Attempt);
        }
        else
        {
            job.State = JobState.Failed;
            if (job.ApprovalId is not null)
            {
                await seals.GaveUp(job);
                return;
            }
            if (job.Kind == JobKind.Preview)
            {
                job.Version.PreviewNotice = "無法產生預覽。";
                return;
            }
            job.Version.Level ??= LevelRules.Final(job.Version.Chosen, Level.L4, Previous(job.Version));
            Ask(job.Version, "inspection_failed");
            Log(job.Version, "version.inspect", "failed", new { step = job.Kind.ToString(), job.Error });
        }
    }

    static Level? Previous(Version version) => version.Document.CurrentVersion is null ? null : version.Document.Level;

    static void Ask(Version version, string reason)
    {
        (version.Safety, version.Reason) = (Safety.NeedsReview, reason);
        if (version.Level is null or < Level.L4) version.Level = Level.L4;
    }

    void Block(Version version, string reason)
    {
        (version.Safety, version.Reason, version.ObjectKey) = (Safety.Blocked, reason, null);
        Log(version, "version.inspect", "blocked", new { reason });
    }

    void Log(Version version, string action, string result, object detail) =>
        audit.Append(new(null, action, result, version.Document.SpaceId, version.DocumentId, version.Id, detail));
}
