using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;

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
        var due = await db.Versions.Where(v => v.Stage == Stage.Approved && v.EffectiveOn <= today).Select(v => v.DocumentId).Distinct().Take(200).ToListAsync(stop);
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
            if (version == due[0]) Log(null, "publish.effective", version, new { version.EffectiveOn });
        }
        foreach (var version in due.Skip(1)) Retire(version, null, new { replacedBy = due[0].Number });
        return due.FirstOrDefault();
    }

    /// <summary>Withdraws the version in force without a successor. Viewers no longer see the document.</summary>
    public async Task Retire(Guid actor, Guid documentId, string? reason)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {documentId} for update");
        var document = await access.Demand(actor, documentId, DocAction.Manage);
        var why = Organization.Text(reason ?? "", "廢止原因", 200);
        var version = await PutIntoForce(documentId) ?? throw new Fault("not_effective", "這份文件目前沒有生效中的版本。");
        Retire(version, actor, new { reason = why });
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
