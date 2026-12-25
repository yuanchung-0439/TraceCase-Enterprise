using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Governance;

/// <summary>Why a document has a last day to be kept, or none.</summary>
public enum Keeping { NoRule, InUse, NeverInForce, Dated }

/// <summary>How long a document must be kept, and who may shorten that.</summary>
public static class Retention
{
    public static readonly Expression<Func<Version, bool>> OnceInForce = v => v.Stage == Stage.Effective || v.Stage == Stage.Retired && v.RetiredOn >= v.EffectiveOn;
    static readonly Func<Version, bool> WasInForce = OnceInForce.Compile();

    /// <summary>The first day on which it may be destroyed. Null while it is in use, was never in force, or has no rule.</summary>
    public static DateOnly? Until(DocumentType? type, IEnumerable<Version> versions)
    {
        var all = versions.ToList();
        if (type?.RetentionYears is not { } years || all.Any(v => v.Stage is Stage.Approved or Stage.Effective)) return null;
        var lived = all.Where(WasInForce).ToList();
        return (type.RetentionFrom == RetentionStart.Effective ? lived.Max(v => v.EffectiveOn) : lived.Max(v => v.RetiredOn))?.AddYears(years);
    }

    public static Keeping Why(DocumentType? type, IReadOnlyCollection<Version> versions) =>
        versions.Any(v => v.Stage is Stage.Approved or Stage.Effective) is var used && !used && !versions.Any(WasInForce) ? Keeping.NeverInForce
        : type?.RetentionYears is null ? Keeping.NoRule : used ? Keeping.InUse : Keeping.Dated;

    /// <summary>Fewer years, counting from an earlier day, or no period: then it may go to the bin, and any period could follow.</summary>
    public static bool Shorter(int? years, RetentionStart from, int? nextYears, RetentionStart nextFrom) =>
        years is { } now && (nextYears is not { } next || next < now || from == RetentionStart.Retired && nextFrom == RetentionStart.Effective);

    public static Task<bool> Lived(TraceDb db, Guid documentId) =>
        db.Versions.Where(v => v.DocumentId == documentId).AnyAsync(OnceInForce);

    public static IQueryable<Guid> Held(TraceDb db) => db.HeldDocuments.Where(h => h.Hold.ReleasedAt == null).Select(h => h.DocumentId);

    /// <summary>A hold comes before every other rule. The database refuses too, in case a path forgets to ask.</summary>
    public static async Task DemandFree(TraceDb db, Guid documentId)
    {
        if (await Held(db).ContainsAsync(documentId))
            throw new Fault("legal_hold", "這份文件在法務保留中，不能刪除、銷毀或變更類型。請洽文管人員。");
    }

    /// <summary>Another type must not end the duty to keep it earlier.</summary>
    public static async Task DemandNotShorter(TraceDb db, Document document, Guid? next)
    {
        var types = await db.DocumentTypes.AsNoTracking().Where(t => t.Id == document.TypeId || t.Id == next).ToDictionaryAsync(t => t.Id);
        if (document.TypeId is not { } id || types[id] is not { RetentionYears: { } kept } now || !await Lived(db, document.Id)) return;
        if (next is not { } then || Shorter(kept, now.RetentionFrom, types[then].RetentionYears, types[then].RetentionFrom))
            throw new Fault("retention_shorter", $"這份文件曾經生效，依目前的類型要從{(now.RetentionFrom == RetentionStart.Retired ? "失效" : "生效")}日起保存 {kept} 年，不能改成更早到期或沒有類型。");
    }

    public static async Task DemandDeletable(TraceDb db, Document document)
    {
        await DemandFree(db, document.Id);
        if (await db.DocumentTypes.AnyAsync(t => t.Id == document.TypeId && t.RetentionYears != null) && await Lived(db, document.Id))
            throw new Fault("retained", "這份文件曾經生效，要依保存期限保存，不能移到回收桶。不再使用時請先廢止，再封存。");
        // Editors may delete, but only a manager may end what readers rely on.
        if (document.TypeId is not null && await db.Versions.AnyAsync(v => v.DocumentId == document.Id && (v.Stage == Stage.Approved || v.Stage == Stage.Effective)))
            throw new Fault("in_force", "這份文件正在生效或等待生效，不能直接刪除。請空間管理者先廢止。");
    }
}

/// <summary>Takes a document out of daily use. Its versions stay as they are.</summary>
public sealed class Archiving(TraceDb db, AccessPolicy access, Audit.AuditLog audit, Editing.CheckOutService checkOuts, Directory.OrganizationCalendar calendar)
{
    public async Task Set(Guid actor, Guid id, bool archived)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {id} for update");
        var document = await access.Demand(actor, id, DocAction.Manage);
        if (archived == document.ArchivedAt is not null) return;
        if (!archived) await DestroyOutcome.DemandStaying(db, id);
        if (archived)
        {
            await checkOuts.DemandEditable(actor, id);
            await Lifecycle.DemandInspected(db, id, "封存");
            var stages = await db.Versions.Where(v => v.DocumentId == id).Select(v => v.Stage).Distinct().ToListAsync();
            if (document.TypeId is null || !stages.Contains(Stage.Retired) || stages.Any(s => s is Stage.InReview or Stage.Approved or Stage.Effective))
                throw new Fault("still_in_use", "只有已經廢止、沒有版本在審核或等待生效的受控文件可以封存。");
        }
        document.ArchivedAt = archived ? calendar.Now : null;
        document.UpdatedAt = calendar.Now;
        audit.Append(new(actor, archived ? "document.archive" : "document.unarchive", "ok", document.SpaceId, id));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
