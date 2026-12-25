using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Jobs;

/// <summary>The only place that moves a version between safety states. The engine reports facts; this decides.</summary>
public sealed class InspectionOutcome(TraceDb db, JobQueue jobs, ObjectStore objects, Policy policy, SealOutcome seals, Publishing publishing, EditOutcome edits, AccessPolicy access, CheckOutService checkOuts, AuditLog audit, TimeProvider clock)
{
    public const string Outage = "dependency_unavailable";
    /// <summary>What the rules can get wrong about an honest file: an example password, or teaching material about attacks.</summary>
    static readonly string[] Disputable = ["secret", "restricted"];

    public async Task Hashed(Guid id, Guid lease, string sha256)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        job.State = JobState.Done;
        IReadOnlyList<string> unused = [];
        var matches = job.Version.Sha256 is null || job.Version.Sha256 == sha256;
        if (matches)
        {
            job.Version.Sha256 = sha256;
            jobs.Add(JobKind.Inspect, job.VersionId);
        }
        else unused = await Block(job.Version, "hash_mismatch");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Drop(unused);
    }

    public async Task Apply(Guid id, Guid lease, InspectResult result)
    {
        if (result is not { Verdict: "ok" or "opaque" or "blocked", Antivirus: "off" or "clean" or "infected" or "large" }
            || result is { Antivirus: "large", Verdict: "ok" }
            || result.Verdict == "blocked" != result.Reason is not null)
            throw new Fault("bad_result", "檢測結果的內容不一致。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        var version = job.Version;
        IReadOnlyList<string> unused = [];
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
            if (result.Verdict == "blocked") unused = await Block(version, result.Reason!);
            else
            {
                version.Level = LevelRules.Final(version.Chosen, result.Level, await Previous(version));
                if (result.Verdict == "opaque") Ask(version, "opaque");
                else if (version.Level >= policy.Hold) Ask(version, "level_hold");
                else jobs.Add(JobKind.Release, version.Id);
                Log(version, "version.inspect", result.Verdict, new { level = version.Level.ToString(), result.Fields, result.Method, result.Antivirus });
            }
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Drop(unused);
    }

    // shortcut: a failed delete leaves an unreachable blocked file in quarantine; add a sweep if the bucket grows.
    async Task Drop(IReadOnlyList<string> quarantined)
    {
        foreach (var key in quarantined) await objects.Delete(Zone.Q, key);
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
        await publishing.Arrive(version, await Previous(version));
        await edits.Released(version, quarantined);
        (version.Safety, version.Reason, version.ObjectKey) = (Safety.Available, null, key);
        (document.CurrentVersion, document.UpdatedAt) = (version.Number, clock.GetUtcNow());
        // A person cleared this one because the engine could not read it, so there is nothing safe to render.
        if (version.ClearedById is null) jobs.Add(JobKind.Preview, version.Id);
        else version.PreviewNotice = "這個檔案經人工查核後開放，不提供線上預覽。";
        Log(version, "version.release", "ok", new { level = version.Level.ToString(), version.Sha256 });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await objects.Delete(Zone.Q, quarantined);
    }

    /// <summary>The uploader says a file was blocked by mistake. From here on it is a review like any other.</summary>
    public async Task Appeal(Guid actor, Guid versionId, string note)
    {
        note = Organization.Text(note, "申訴理由", 500, lines: true);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from versions where id = {versionId}) for update");
        var version = await db.Versions.Include(v => v.Document).SingleOrDefaultAsync(v => v.Id == versionId && v.UploadedById == actor) ?? throw AccessPolicy.Missing();
        await access.Demand(actor, version.DocumentId, DocAction.Edit);
        if (!await Appealable(db, clock.GetUtcNow()).AnyAsync(v => v.Id == versionId))
            throw new Fault("no_appeal", "這個檔案不能申請查核，可能已經處理過、超過期限，或已有較新的版本。請修正後重新上傳。");
        await checkOuts.DemandEditable(actor, version.DocumentId);
        await Lifecycle.DemandInspected(db, version.DocumentId, "申請查核");
        (version.Appeal, version.AppealUntil) = (note, null);
        version.Level = LevelRules.Final(version.Chosen, Level.L4, await Previous(version));
        Ask(version, "appeal");
        audit.Append(new(actor, "version.appeal", "ok", version.Document.SpaceId, version.DocumentId, version.Id, new { note }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>An older file must not come back over a newer one.</summary>
    public static IQueryable<Version> Appealable(TraceDb db, DateTimeOffset now) => db.Versions.Where(v => v.Safety == Safety.Blocked && v.AppealUntil > now
        && !db.Versions.Any(n => n.DocumentId == v.DocumentId && n.Number > v.Number && n.Safety != Safety.Blocked));

    /// <summary>A person decides about a file the engine could not judge.</summary>
    public async Task Reviewed(Guid reviewer, Guid versionId, bool approve, string note)
    {
        note = Organization.Text(note, "查核說明", 500, lines: true);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = (select document_id from versions where id = {versionId}) for update");
        var version = await db.Versions.Include(v => v.Document).SingleOrDefaultAsync(v => v.Id == versionId && v.Safety == Safety.NeedsReview)
            ?? throw AccessPolicy.Missing();
        if (version.UploadedById == reviewer || await db.VersionEditors.AnyAsync(e => e.VersionId == versionId && e.PersonId == reviewer)) throw new Fault("self_review", "不可查核自己上傳或參與編輯的檔案，請由另一位資安人員處理。", 403);
        if (approve && version.Level == Level.L5)
            throw new Fault("approval_required", "L5 極機密文件需要雙人核准，此功能尚未開放。目前只能退回。", 403);
        IReadOnlyList<string> unused = [];
        version.ReviewNote = note;
        audit.Append(new(reviewer, "version.clear", approve ? "ok" : "rejected", version.Document.SpaceId, version.DocumentId, version.Id, new { note, version.Reason }));
        if (approve)
        {
            (version.Safety, version.Reason, version.ClearedById) = (Safety.Checking, null, reviewer);
            jobs.Add(JobKind.Release, version.Id);
        }
        else unused = await Block(version, "rejected");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Drop(unused);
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
            job.Version.Level ??= LevelRules.Final(job.Version.Chosen, Level.L4, await Previous(job.Version));
            Ask(job.Version, "inspection_failed");
            Log(job.Version, "version.inspect", "failed", new { step = job.Kind.ToString(), job.Error });
        }
    }

    /// <summary>The newest version counts, not the document, which keeps the level of the version in force.</summary>
    Task<Level?> Previous(Version version) =>
        db.Versions.Where(v => v.DocumentId == version.DocumentId && v.Number == version.Document.CurrentVersion).Select(v => v.Level).SingleOrDefaultAsync();

    static void Ask(Version version, string reason)
    {
        (version.Safety, version.Reason) = (Safety.NeedsReview, reason);
        if (version.Level is null or < Level.L4) version.Level = Level.L4;
    }

    /// <summary>Returns the files to delete once this is stored.</summary>
    async Task<IReadOnlyList<string>> Block(Version version, string reason)
    {
        var unused = await edits.Blocked(version, reason);
        (version.Safety, version.Reason) = (Safety.Blocked, reason);
        Log(version, "version.inspect", "blocked", new { reason });
        // Work from the online editor is kept by its session instead.
        if (Disputable.Contains(reason) && !await db.EditSessions.AnyAsync(s => s.VersionId == version.Id))
        {
            version.AppealUntil = clock.GetUtcNow() + EditOutcome.Kept;
            return [];
        }
        // Under a legal hold the file stays in quarantine, where nobody can open it.
        if (await Governance.Retention.Held(db).ContainsAsync(version.DocumentId)) return [.. unused.Where(k => k != version.ObjectKey)];
        version.ObjectKey = null;
        return unused;
    }

    void Log(Version version, string action, string result, object detail) =>
        audit.Append(new(null, action, result, version.Document.SpaceId, version.DocumentId, version.Id, detail));
}
