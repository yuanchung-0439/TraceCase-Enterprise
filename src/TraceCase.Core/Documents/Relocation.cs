using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Jobs;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Core.Documents;

/// <summary>
/// Moves a version to the storage of a lower level. Copy, read back, switch, delete: whenever a server is lost,
/// the database points at a complete file. A copy left behind was approved for that level, and is overwritten next time.
/// </summary>
public sealed class Relocation(TraceDb db, JobQueue jobs, ObjectStore objects, ApprovalService approvals, AuditLog audit)
{
    public async Task Run(Guid id, Guid lease, CancellationToken stop)
    {
        var version = (await jobs.Check(id, lease)).Version;
        var approval = await db.Approvals.AsNoTracking().SingleAsync(a => db.Jobs.Any(j => j.Id == id && j.ApprovalId == a.Id), stop);
        var level = LowerLevelOutcome.Target(approval);
        var (from, to) = (version.Zone, ObjectStore.ZoneOf(level));
        // Checked first, so a damaged file never leaves its place.
        if (await Hash(from, version.ObjectKey!, stop) != version.Sha256) throw new InvalidDataException("integrity");
        List<string> keys = [version.ObjectKey!];
        foreach (var file in await db.Renditions.AsNoTracking().Where(r => r.VersionId == version.Id).Select(r => r.ApprovalId).ToListAsync(stop))
            keys.AddRange(await objects.List(from, SealOutcome.Folder(file)));
        foreach (var key in keys)
        {
            string copied;
            await using (var source = await objects.Open(from, key, stop)) (copied, _) = await objects.Write(to, key, source, stop);
            if (await Hash(to, key, stop) != copied) throw new IOException($"{key} was not stored completely.");
        }
        var pages = await objects.List(from, version.PageKey(0)[..^"0.json".Length]);

        await using (var tx = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            var job = await jobs.Hold(id, lease);
            job.State = JobState.Done;
            if (await approvals.Working(approval.Id, ApprovalState.Signing) is not { } current) keys = [];
            else
            {
                (version, var document) = (job.Version, job.Version.Document);
                audit.Append(new(null, "document.lower", "ok", document.SpaceId, document.Id, version.Id, new { approval = approval.Id, from = version.Level.ToString(), to = level.ToString(), version.Sha256 }));
                version.Level = level;
                // A newer version keeps the document at its own level.
                if (document.CurrentVersion == version.Number && !await Lifecycle.Waits(db, version)) document.Level = level;
                if (version.ClearedById is null)
                {
                    // What a page may show depends on the level, so the pages are drawn again.
                    version.PreviewPages = 0;
                    jobs.Add(JobKind.Preview, version.Id);
                }
                current.Problem = null; // An outage is over.
                await approvals.Complete(current, version);
            }
            await db.SaveChangesAsync(CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
        }
        // shortcut: a failed delete leaves an unreachable copy at the higher level; add a sweep if the buckets grow.
        if (keys.Count > 0) foreach (var key in keys.Concat(pages)) await objects.Delete(from, key);
    }

    async Task<string> Hash(Zone zone, string key, CancellationToken stop)
    {
        await using var content = await objects.Open(zone, key, stop);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, stop));
    }
}
