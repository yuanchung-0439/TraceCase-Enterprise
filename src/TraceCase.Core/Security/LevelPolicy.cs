using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;

namespace TraceCase.Core.Security;

/// <summary>What may be adjusted. L4 always needs an approval and L5 is never handed out, so neither is here.</summary>
public sealed record PolicyTerms(DownloadRule L1, DownloadRule L2, DownloadRule L3, int DownloadMinutes, int BulkDownloads, int NightFrom, int NightTo);

public enum PolicyState { Proposed, Active, Rejected, Superseded }

public sealed class LevelPolicy
{
    public int Revision { get; init; }
    public required PolicyTerms Terms { get; init; }
    public PolicyState State { get; set; }
    public required string Reason { get; init; }
    public required Guid ProposedById { get; init; }
    public required DateTimeOffset ProposedAt { get; init; }
    public Guid? DecidedById { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Note { get; set; }
}

/// <summary>Always read from the database, so a decision counts at once on every server.</summary>
public sealed class LevelPolicies(TraceDb db, Notifier notices, AuditLog audit, OrganizationCalendar calendar, IConfiguration configuration)
{
    /// <summary>What counts until two people decide something else.</summary>
    public PolicyTerms Initial => new(DownloadRule.Direct, DownloadRule.Direct, DownloadRule.Purpose, configuration.GetValue("Approvals:DownloadMinutes", 15), 50, 22, 6);

    public async Task<PolicyTerms> Current() =>
        await db.LevelPolicies.AsNoTracking().Where(p => p.State == PolicyState.Active).Select(p => p.Terms).SingleOrDefaultAsync() ?? Initial;

    public async Task<DownloadRule> Download(Level level) => level >= Level.L4 ? DownloadRule.Approval
        : await Current() is var terms && level == Level.L3 ? terms.L3 : level == Level.L2 ? terms.L2 : terms.L1;

    public async Task<LevelPolicy> Propose(Guid actor, PolicyTerms terms, string reason)
    {
        if (!Enum.IsDefined(terms.L3) || terms.L1 > terms.L2 || terms.L2 > terms.L3 || terms.DownloadMinutes is < 1 or > 1440 || terms.BulkDownloads is < 5 or > 10_000
            || terms.NightFrom is < 0 or > 23 || terms.NightTo is < 0 or > 23)
            throw new Fault("bad_policy", "較高分級的下載方式不能比較低分級寬鬆；許可需為 1 到 1440 分鐘，大量下載門檻需為 5 到 10000 份，夜間時段需為 0 到 23 時。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock({Locks.LevelPolicy})");
        if (await db.LevelPolicies.AnyAsync(p => p.State == PolicyState.Proposed)) throw new Fault("policy_waiting", "已有一份政策變更等待核准，請先處理。");
        var policy = new LevelPolicy { Terms = terms, Reason = Organization.Text(reason, "變更原因", 500, lines: true), ProposedById = actor, ProposedAt = calendar.Now };
        db.LevelPolicies.Add(policy);
        await db.SaveChangesAsync();
        audit.Append(new(actor, "policy.propose", "ok", Detail: new { policy.Revision, terms, policy.Reason }));
        foreach (var person in await notices.With(Duty.Security | Duty.Audit)) if (person != actor) notices.Tell(person, NoticeKind.PolicyProposed);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return policy;
    }

    public async Task Decide(Guid actor, int revision, bool approve, string note)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock({Locks.LevelPolicy})");
        var policy = await db.LevelPolicies.SingleOrDefaultAsync(p => p.Revision == revision && p.State == PolicyState.Proposed) ?? throw new Fault("wrong_state", "這份政策變更已經處理完成，請重新整理頁面。");
        if (policy.ProposedById == actor) throw SecurityCases.SecondPerson();
        (policy.DecidedById, policy.DecidedAt, policy.Note) = (actor, calendar.Now, Organization.Text(note, "說明", 500, lines: true));
        if (approve) await db.LevelPolicies.Where(p => p.State == PolicyState.Active).ExecuteUpdateAsync(p => p.SetProperty(x => x.State, PolicyState.Superseded));
        policy.State = approve ? PolicyState.Active : PolicyState.Rejected;
        audit.Append(new(actor, "policy.decide", approve ? "ok" : "rejected", Detail: new { revision, policy.Terms, policy.Note }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
