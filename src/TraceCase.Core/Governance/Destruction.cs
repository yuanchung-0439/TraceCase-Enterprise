using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Signing;
using TraceCase.Core.Spaces;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Governance;

public sealed record DestroyedVersion(int Number, string? Sha256, long Size, DateTimeOffset UploadedAt, string? SignedSha256);

/// <summary>What is left of a destroyed document. Never changed.</summary>
public sealed class DestructionCertificate
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid DocumentId { get; init; }
    public required Guid ApprovalId { get; init; }
    public required string Name { get; init; }
    public string? Type { get; init; }
    public required string SpaceName { get; init; }
    public required string Reason { get; init; }
    public required DateTimeOffset At { get; init; }
    /// <summary>Copies in backups are gone by then.</summary>
    public required DateOnly BackupsUntil { get; init; }
    public required JsonDocument Versions { get; init; }
}

/// <summary>A document may only go when its time is over and nobody needs it. Two people decide: a manager of the space and records staff.</summary>
public sealed class DestroyOutcome(TraceDb db, AccessPolicy access, JobQueue jobs, OrganizationCalendar calendar) : IApprovalOutcome
{
    public const int DaysInBin = 30;
    static readonly ApprovalState[] Unfinished = [ApprovalState.Open, ApprovalState.Signing, ApprovalState.Failed];

    public ApprovalKind Kind => ApprovalKind.Destroy;

    public async Task Open(Approval approval, Version version, JsonElement? terms)
    {
        var document = await access.DemandEnding(approval.RequesterId, version.DocumentId);
        if (await db.Approvals.AnyAsync(a => a.DocumentId == document.Id && a.Kind == Kind && Unfinished.Contains(a.State)))
            throw new Fault("already_requested", "這份文件已經有銷毀申請在處理。");
        if (await db.Approvals.AnyAsync(a => a.DocumentId == document.Id && a.ClosedAt == null)) throw new Fault("case_open", "這份文件還有其他簽核案沒有結束，請先處理。");
        await Lifecycle.DemandInspected(db, document.Id, "申請銷毀");
    }

    public Task Check(Approval approval, Version version) => DemandDue(version.Document);

    public async Task DemandDue(Document document)
    {
        await Retention.DemandFree(db, document.Id);
        if (document is { ArchivedAt: null, DeletedAt: null }) throw new Fault("still_in_use", "只有已封存，或已在回收桶的文件可以銷毀。");
        var type = await db.DocumentTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == document.TypeId);
        if (type is not null && await Retention.Lived(db, document.Id))
        {
            var until = Retention.Until(type, await db.Versions.AsNoTracking().Where(v => v.DocumentId == document.Id).ToListAsync());
            if (until is null) throw new Fault("no_retention", $"「{type.Name}」還沒有設定保存期限，無法判斷能不能銷毀。請文管人員先設定。");
            if (until > calendar.Today) throw new Fault("too_early", $"保存期限到 {until:yyyy-MM-dd} 才期滿，目前不能銷毀。");
        }
        else if (document.DeletedAt?.AddDays(DaysInBin) > calendar.Now)
            throw new Fault("too_early", $"文件要在回收桶滿 {DaysInBin} 天才能銷毀，最早是 {calendar.At(document.DeletedAt.Value.AddDays(DaysInBin)):yyyy-MM-dd}。");
    }

    public Task<ApprovalState> Apply(Approval approval, Version version)
    {
        if (version.Document.DestroyedAt is not null) return Task.FromResult(ApprovalState.Done);
        jobs.Add(JobKind.Destroy, version.Id, approval.Id);
        return Task.FromResult(ApprovalState.Signing);
    }

    public Task Close(Approval approval, Version version) => Task.CompletedTask;

    /// <summary>Everyone agreed and the files are about to go. Taking the document back out now would leave an empty shell.</summary>
    public static async Task DemandStaying(TraceDb db, Guid documentId)
    {
        if (await db.Approvals.AnyAsync(a => a.DocumentId == documentId && a.Kind == ApprovalKind.Destroy && a.State == ApprovalState.Signing))
            throw new Fault("being_destroyed", "這份文件已核准銷毀，正在處理，不能再取回。");
    }
}

/// <summary>
/// First the decision becomes final, then the files go, then the certificate is written. A lost server leaves
/// the job open, and the next one starts again from the first file that is still there.
/// </summary>
public sealed class Destruction(TraceDb db, JobQueue jobs, ObjectStore objects, ApprovalService approvals, DestroyOutcome rules, AuditLog audit, OrganizationCalendar calendar, IConfiguration configuration)
{
    public async Task Run(Guid id, Guid lease, CancellationToken stop)
    {
        if (!await Decide(id, lease)) return;
        var document = (await jobs.Check(id, lease)).Version.DocumentId;
        await Erase(db, objects, document, stop);
        await Finish(id, lease);
    }

    /// <summary>False when it may not go on. From here no hold can be placed, and before that a hold stops it.</summary>
    async Task<bool> Decide(Guid id, Guid lease)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var job = await jobs.Hold(id, lease);
        var document = job.Version.Document;
        if (document.DestroyedAt is not null) return true;
        if (await approvals.Working(job.ApprovalId!.Value, ApprovalState.Signing) is not { } approval) job.State = JobState.Done;
        else
            try
            {
                await rules.DemandDue(document);
                document.DestroyedAt = calendar.Now;
            }
            catch (Fault refused)
            {
                job.State = JobState.Done;
                await approvals.Fail(approval, job.Version, refused.Code);
            }
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        return document.DestroyedAt is not null;
    }

    /// <summary>Looks in every zone, because an interrupted move may have left a copy where nothing points to.</summary>
    public static async Task Erase(TraceDb db, ObjectStore objects, Guid document, CancellationToken stop)
    {
        var versions = await db.Versions.Where(v => v.DocumentId == document).Select(v => new { v.Id, v.ObjectKey }).ToListAsync(stop);
        var ids = versions.Select(v => v.Id).ToList();
        string[] folders = [.. ids.SelectMany(v => new[] { $"versions/{v:n}", $"previews/{v:n}/" }),
            .. (await db.Approvals.Where(a => a.DocumentId == document).Select(a => a.Id).ToListAsync(stop)).Select(SealOutcome.Folder),
            .. versions.Select(v => v.ObjectKey).OfType<string>(),
            .. await db.Uploads.Where(u => u.VersionId != null && ids.Contains(u.VersionId.Value)).Select(u => u.Key).ToListAsync(stop),
            .. await db.EditSessions.Where(e => e.DocumentId == document && e.WorkingKey != null).Select(e => e.WorkingKey!).ToListAsync(stop)];
        foreach (var zone in Enum.GetValues<Zone>())
            foreach (var folder in folders.Distinct())
            {
                stop.ThrowIfCancellationRequested();
                foreach (var key in await objects.List(zone, folder)) await objects.Delete(zone, key);
                if ((await objects.List(zone, folder)).Count > 0) throw new IOException($"{folder} is still in {zone}.");
            }
    }

    async Task Finish(Guid id, Guid lease)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var job = await jobs.Hold(id, lease);
        job.State = JobState.Done;
        var document = job.Version.Document;
        var approval = (await approvals.Working(job.ApprovalId!.Value, ApprovalState.Signing))!;
        var versions = await db.Versions.Where(v => v.DocumentId == document.Id).OrderBy(v => v.Number).ToListAsync(CancellationToken.None);
        var ids = versions.Select(v => v.Id).ToList();
        var signed = (await db.Renditions.Where(r => ids.Contains(r.VersionId) && r.SignedAt != null).ToListAsync(CancellationToken.None)).ToLookup(r => r.VersionId, r => r.SignedSha256);
        var days = configuration.GetValue("Governance:BackupDays", 35);
        db.DestructionCertificates.Add(new()
        {
            DocumentId = document.Id, ApprovalId = approval.Id, Name = document.Name, Reason = approval.Reason, At = document.DestroyedAt!.Value, BackupsUntil = calendar.Today.AddDays(days),
            Type = await db.DocumentTypes.Where(t => t.Id == document.TypeId).Select(t => t.Name).SingleOrDefaultAsync(CancellationToken.None),
            SpaceName = await db.Spaces.Where(s => s.Id == document.SpaceId).Select(s => s.Kind == SpaceKind.Personal ? db.People.Where(o => o.Id == s.OwnerId).Select(o => o.Name).First() + "的個人空間" : s.Name).SingleAsync(CancellationToken.None),
            Versions = JsonSerializer.SerializeToDocument(versions.Select(v => new DestroyedVersion(v.Number, v.Sha256, v.Size, v.CreatedAt, signed[v.Id].LastOrDefault())), JsonSerializerOptions.Web),
        });
        foreach (var version in versions) (version.ObjectKey, version.Findings, version.PreviewPages) = (null, null, 0);
        await db.Passages.Where(p => ids.Contains(p.VersionId)).ExecuteDeleteAsync(CancellationToken.None);
        await db.Grants.Where(g => g.DocumentId == document.Id).ExecuteDeleteAsync(CancellationToken.None);
        await db.CheckOuts.Where(c => c.DocumentId == document.Id).ExecuteDeleteAsync(CancellationToken.None);
        var now = calendar.Now;
        await db.Comments.Where(c => c.DocumentId == document.Id).ExecuteUpdateAsync(c => c.SetProperty(x => x.Body, "").SetProperty(x => x.DeletedAt, x => x.DeletedAt ?? now), CancellationToken.None);
        await db.ExternalLinks.Where(l => ids.Contains(l.VersionId) && l.RevokedAt == null).ExecuteUpdateAsync(l => l.SetProperty(x => x.RevokedAt, now), CancellationToken.None);
        audit.Append(new(null, "document.destroy", "ok", document.SpaceId, document.Id, Detail: new { approval = approval.Id, versions = versions.Select(v => new { v.Number, v.Sha256 }) }));
        approval.Problem = null; // An outage is over.
        await approvals.Complete(approval, job.Version);
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }
}
