using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Documents;

/// <summary>S1 is an approval on the platform. S2 adds the company's signature to a PDF.</summary>
public enum SignatureLevel { S1 = 1, S2 }

/// <summary>A document with a type is controlled: it must be approved before viewers may read it.</summary>
public sealed class DocumentType
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public required SignatureLevel Signature { get; set; }
    /// <summary>False keeps existing documents as they are, but new ones cannot choose it.</summary>
    public bool Active { get; set; } = true;
}

public sealed record DocumentTypeInput(string Name, SignatureLevel Signature, bool Active = true);

public sealed class DocumentTypes(TraceDb db, AuditLog audit)
{
    public async Task<DocumentType> Save(Guid actor, Guid? id, DocumentTypeInput input)
    {
        var name = Organization.Text(input.Name, "類型名稱", 40);
        var type = id is null ? null : await db.DocumentTypes.SingleOrDefaultAsync(t => t.Id == id) ?? throw Missing();
        if (type is null) db.DocumentTypes.Add(type = new() { Name = name, Signature = input.Signature });
        (type.Name, type.Signature, type.Active) = (name, input.Signature, input.Active);
        audit.Append(new(actor, "type.set", "ok", Detail: new { type.Id, type.Name, signature = type.Signature.ToString(), type.Active }));
        await db.SaveChangesAsync();
        return type;
    }

    public static Fault Missing() => new("type_missing", "找不到這個文件類型，或它已停用。", 422);
}
