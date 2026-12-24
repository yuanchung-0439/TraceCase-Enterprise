using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;

namespace TraceCase.Core.Approvals;

/// <summary>Lets someone decide for this person, from the start of From to the end of To.</summary>
public sealed class Delegation
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid PersonId { get; init; }
    public required Guid DelegateId { get; init; }
    public required DateOnly From { get; init; }
    public required DateOnly To { get; init; }
}

public sealed record DelegationInput(Guid DelegateId, DateOnly From, DateOnly To);

public sealed class Delegations(TraceDb db, AuditLog audit)
{
    public async Task Save(Guid actor, DelegationInput[] input)
    {
        if (input.Length > 20) throw new Fault("bad_delegation", "代理設定最多 20 筆。", 422);
        foreach (var d in input)
        {
            if (d.To < d.From) throw new Fault("bad_delegation", "代理的結束日期不可早於開始日期。", 422);
            if (d.DelegateId == actor || !await db.People.AnyAsync(p => p.Id == d.DelegateId && p.Active))
                throw new Fault("bad_delegation", "請選擇自己以外、使用中的人員作為代理人。", 422);
        }
        db.Delegations.RemoveRange(await db.Delegations.Where(d => d.PersonId == actor).ToListAsync());
        db.Delegations.AddRange(input.Select(d => new Delegation { PersonId = actor, DelegateId = d.DelegateId, From = d.From, To = d.To }));
        audit.Append(new(actor, "delegation.set", "ok", Detail: new { delegations = input }));
        await db.SaveChangesAsync();
    }
}
