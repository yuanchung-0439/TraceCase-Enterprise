using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Documents;

/// <summary>S1 is an approval on the platform. S2 adds the company's signature to a PDF. For S3 named people sign the PDF with their own cards.</summary>
public enum SignatureLevel { S1 = 1, S2, S3 }

/// <summary>Which day the time to keep a document counts from.</summary>
public enum RetentionStart { Retired, Effective }

/// <summary>A document with a type is controlled: it must be approved before viewers may read it.</summary>
public sealed class DocumentType
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public required SignatureLevel Signature { get; set; }
    /// <summary>False keeps existing documents as they are, but new ones cannot choose it.</summary>
    public bool Active { get; set; } = true;
    /// <summary>Null means that nobody decided yet. Such documents are never destroyed.</summary>
    public int? RetentionYears { get; set; }
    public RetentionStart RetentionFrom { get; set; }
    /// <summary>How often the responsible person confirms that it is still right. Null means never.</summary>
    public int? ReviewMonths { get; set; }
}

public sealed record DocumentTypeInput(string Name, SignatureLevel Signature, bool Active = true, int? RetentionYears = null, RetentionStart RetentionFrom = RetentionStart.Retired, int? ReviewMonths = null);

public sealed class DocumentTypes(TraceDb db, AuditLog audit)
{
    public async Task<DocumentType> Save(Guid actor, Guid? id, DocumentTypeInput input)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var name = Organization.Text(input.Name, "類型名稱", 40);
        if (input.RetentionYears is < 1 or > 100 || input.ReviewMonths is < 1 or > 120)
            throw new Fault("bad_rule", "保存期限需為 1 到 100 年，複審週期需為 1 到 120 個月。", 422);
        var type = id is null ? null : await db.DocumentTypes.SingleOrDefaultAsync(t => t.Id == id) ?? throw Missing();
        if (type is null) db.DocumentTypes.Add(type = new() { Name = name, Signature = input.Signature });
        if (Governance.Retention.Shorter(type.RetentionYears, type.RetentionFrom, input.RetentionYears, input.RetentionFrom))
        {
            // Whoever adds a hold locks its documents, so none can slip in between.
            await db.Database.ExecuteSqlAsync($"select 1 from documents where type_id = {type.Id} for share");
            if (await Governance.Retention.Held(db).AnyAsync(h => db.Documents.Any(d => d.Id == h && d.TypeId == type.Id)))
                throw new Fault("legal_hold", "這個類型有文件在法務保留中，保存期限只能延長，不能縮短。");
            // One person sets the period and may also approve the destruction, so it must not end early for what already counts on it.
            if (await db.Versions.Where(v => v.Document.TypeId == type.Id && v.Document.DestroyedAt == null).AnyAsync(Governance.Retention.OnceInForce))
                throw new Fault("retention_shorter", "這個類型已有文件生效過，保存期限只能延長，不能縮短或取消。新文件需要較短的期限時，請建立新的類型。");
        }
        var before = new { type.RetentionYears, type.RetentionFrom, type.ReviewMonths };
        (type.Name, type.Signature, type.Active) = (name, input.Signature, input.Active);
        (type.RetentionYears, type.RetentionFrom, type.ReviewMonths) = (input.RetentionYears, input.RetentionFrom, input.ReviewMonths);
        audit.Append(new(actor, "type.set", "ok", Detail: new { type.Id, type.Name, signature = type.Signature.ToString(), type.Active, before, after = new { type.RetentionYears, type.RetentionFrom, type.ReviewMonths } }));
        await db.SaveChangesAsync();
        if (before.ReviewMonths != type.ReviewMonths) await Governance.Reviews.PlanAll(db, type.Id);
        await tx.CommitAsync();
        return type;
    }

    public static Fault Missing() => new("type_missing", "找不到這個文件類型，或它已停用。", 422);
}
