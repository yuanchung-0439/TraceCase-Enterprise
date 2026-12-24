using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Governance;

/// <summary>Keeps documents for a dispute or an investigation. While it lasts, nobody can remove them.</summary>
public sealed class LegalHold
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; init; }
    public required string Reason { get; init; }
    public required Guid CreatedById { get; init; }
    public required DateTimeOffset At { get; init; }
    public DateTimeOffset? ReleasedAt { get; set; }
    public Guid? ReleasedById { get; set; }
    public string? ReleaseNote { get; set; }
}

public sealed class HeldDocument
{
    public required Guid HoldId { get; init; }
    public LegalHold Hold { get; init; } = null!;
    public required Guid DocumentId { get; init; }
}

public sealed record HoldInput(string Name, string Reason);
public sealed record HeldInput(Guid[] DocumentIds);

public sealed class HoldService(TraceDb db, AuditLog audit, TimeProvider clock)
{
    public async Task<LegalHold> Place(Guid actor, HoldInput input)
    {
        var hold = new LegalHold { Name = Organization.Text(input.Name, "保留名稱", 100), Reason = Organization.Text(input.Reason, "保留原因", 1000, lines: true), CreatedById = actor, At = clock.GetUtcNow() };
        db.LegalHolds.Add(hold);
        audit.Append(new(actor, "hold.place", "ok", Detail: new { hold.Id, hold.Name, hold.Reason }));
        await db.SaveChangesAsync();
        return hold;
    }

    public async Task Add(Guid actor, Guid id, Guid[] documentIds)
    {
        if (documentIds.Length is 0 or > 200) throw new Fault("bad_selection", "一次請選擇 1 到 200 份文件。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        // Whoever is deleting one of them now finishes first, and is then found below.
        var found = await db.Documents.FromSql($"select * from documents where id = any({documentIds}) and destroyed_at is null order by id for update").Select(d => new { d.Id, d.SpaceId }).ToListAsync();
        var hold = await Open(id);
        if (found.Count != documentIds.Distinct().Count()) throw new Fault("document_missing", "有文件找不到或已經銷毀，請重新搜尋。", 422);
        var already = await db.HeldDocuments.Where(h => h.HoldId == id && documentIds.Contains(h.DocumentId)).Select(h => h.DocumentId).ToListAsync();
        foreach (var document in found.Where(d => !already.Contains(d.Id)))
        {
            db.HeldDocuments.Add(new() { HoldId = id, DocumentId = document.Id });
            audit.Append(new(actor, "hold.add", "ok", document.SpaceId, document.Id, Detail: new { hold = hold.Id, hold.Name }));
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task Release(Guid actor, Guid id, string note)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var hold = await Open(id);
        (hold.ReleaseNote, hold.ReleasedAt, hold.ReleasedById) = (Organization.Text(note, "解除原因", 1000, lines: true), clock.GetUtcNow(), actor);
        audit.Append(new(actor, "hold.release", "ok", Detail: new { hold.Id, hold.Name, note = hold.ReleaseNote }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    async Task<LegalHold> Open(Guid id)
    {
        await db.Database.ExecuteSqlAsync($"select 1 from legal_holds where id = {id} for update");
        var hold = await db.LegalHolds.SingleOrDefaultAsync(h => h.Id == id) ?? throw AccessPolicy.Missing();
        return hold.ReleasedAt is null ? hold : throw new Fault("hold_released", "這項保留已經解除，請建立新的保留。");
    }
}
