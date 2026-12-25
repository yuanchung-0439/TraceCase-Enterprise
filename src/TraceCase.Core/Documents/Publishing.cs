using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Governance;
using TraceCase.Core.Spaces;

namespace TraceCase.Core.Documents;

/// <summary>Puts approved versions into force on their day and takes them out again. Callers of PutIntoForce hold the document.</summary>
public sealed class Publishing(TraceDb db, AccessPolicy access, AuditLog audit, OrganizationCalendar calendar)
{
    // The engine knows the same list. It is here too, so people hear it before they submit.
    static readonly HashSet<string> Printable = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".docx", ".xlsx", ".pptx", ".doc", ".xls", ".ppt", ".odt", ".ods", ".odp", ".rtf" };

    public static void DemandPrintable(string name)
    {
        if (!Printable.Contains(Path.GetExtension(name)))
            throw new Fault("not_printable", "這種檔案無法轉成 PDF，不能加上公司簽章。請改用 Office 文件或 PDF，或改選不需要公司簽章的文件類型。", 422);
    }

    /// <summary>Runs every minute on every server. Readers already go by the date, so running late changes nothing for them.</summary>
    public async Task TakeEffect(CancellationToken stop = default)
    {
        var today = calendar.Today;
        var due = await db.Versions.Where(v => v.Stage == Stage.Approved && v.EffectiveOn <= today).Select(v => v.DocumentId).Distinct().Order().Take(200).ToListAsync(stop);
        foreach (var id in due)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(stop);
            // Someone is working on it, or the other server is here already. The next round comes in a minute.
            var free = await db.Database.SqlQuery<int>($"""select 1 as "Value" from documents where id = {id} for update skip locked""").ToListAsync(stop);
            if (free.Count == 0) continue;
            await PutIntoForce(id);
            await db.SaveChangesAsync(stop);
            await tx.CommitAsync(stop);
        }
    }

    /// <summary>The highest version whose day has come is in force. All lower ones are retired in the same step.</summary>
    internal async Task<Version?> PutIntoForce(Guid documentId)
    {
        var due = (await db.Versions.Include(v => v.Document).Where(v => v.DocumentId == documentId).ToListAsync())
            .Where(Lifecycle.InForce(calendar.Today).Compile()).OrderByDescending(v => v.Number).ToList();
        foreach (var version in due.Where(v => v.Stage == Stage.Approved))
        {
            Lifecycle.Move(version, Stage.Effective);
            if (version != due[0]) continue;
            await Settle(version);
            Log(null, "publish.effective", version, new { version.EffectiveOn });
        }
        if (due.Count > 0) await Reviews.Plan(db, due[0].Document, due[0].EffectiveOn);
        foreach (var version in due.Skip(1)) Retire(version, null, new { replacedBy = due[0].Number });
        return due.FirstOrDefault();
    }

    /// <summary>
    /// A new version is ready to use. When it is more sensitive than the last one, shares wait for the responsible person.
    /// While readers go by an earlier version, only people who also see drafts are concerned.
    /// </summary>
    internal async Task Arrive(Version version, Level? last)
    {
        var waits = await Lifecycle.Waits(db, version);
        if (version.Level > last) await Suspend(version, last.Value, g => !waits || g.Role >= SpaceRole.Editor);
        if (!waits) version.Document.Level = version.Level!.Value;
    }

    /// <summary>Readers now go by this version. Those who see drafts were dealt with when it arrived.</summary>
    internal async Task Settle(Version version)
    {
        var last = version.Document.Level;
        version.Document.Level = version.Level!.Value;
        if (version.Level > last) await Suspend(version, last, g => g.Role < SpaceRole.Editor);
    }

    async Task Suspend(Version version, Level from, Expression<Func<Grant, bool>> which)
    {
        var now = calendar.Now;
        var suspended = await db.Grants.Where(g => g.DocumentId == version.DocumentId && g.SuspendedAt == null).Where(which)
            .ExecuteUpdateAsync(g => g.SetProperty(x => x.SuspendedAt, now));
        if (suspended > 0) Log(null, "share.suspend", version, new { from = from.ToString(), to = version.Level.ToString(), suspended });
    }

    /// <summary>Ends the version in force and those approved for a later day. Viewers no longer see the document.</summary>
    public async Task Retire(Guid actor, Guid documentId, string? reason)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {documentId} for update");
        var document = await access.Demand(actor, documentId, DocAction.Manage);
        var why = Organization.Text(reason ?? "", "廢止原因", 200);
        await PutIntoForce(documentId);
        var open = db.Versions.Local.Where(v => v.DocumentId == documentId && v.Stage is Stage.Approved or Stage.Effective).ToList();
        if (open.Count == 0) throw new Fault("not_effective", "這份文件目前沒有生效中或等待生效的版本。");
        foreach (var version in open) Retire(version, actor, new { reason = why });
        await Reviews.Plan(db, document, null);
        document.UpdatedAt = calendar.Now;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    void Retire(Version version, Guid? actor, object detail)
    {
        Lifecycle.Move(version, Stage.Retired);
        version.RetiredOn = calendar.Today;
        Log(actor, "publish.retire", version, detail);
    }

    void Log(Guid? actor, string action, Version version, object detail) =>
        audit.Append(new(actor, action, "ok", version.Document.SpaceId, version.DocumentId, version.Id, detail));
}
