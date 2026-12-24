using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Sharing;

/// <summary>Until is the last day it works. Level is filled in here and shows what the signers agreed to.</summary>
public sealed record ExternalTerms(string? Recipient = null, DateOnly? Until = null, int? Downloads = null, Level? Level = null);

public sealed class ExternalLinkService(TraceDb db, AccessPolicy access, AuditLog audit, OrganizationCalendar calendar, ExternalSettings settings)
{
    const int TokenBytes = 32, LongestDays = 30, MostDownloads = 100;

    /// <summary>What may leave at all, whoever approves it.</summary>
    public async Task Demand(Guid actor, Version version)
    {
        var document = await access.Demand(actor, version.DocumentId, DocAction.Edit);
        if (LevelRules.Of(version) >= Level.L4) throw new Fault("external_forbidden", "L4 以上的文件不能對外分享。", 403);
        if (document.TypeId is not null && await access.InForce(document.Id).OrderByDescending(v => v.Number).Select(v => (Guid?)v.Id).FirstOrDefaultAsync() != version.Id)
            throw new Fault("not_effective", "受控文件只能對外分享生效中的版本。", 422);
    }

    public ExternalTerms Terms(ExternalTerms input, Version version)
    {
        var until = input.Until ?? calendar.Today.AddDays(7);
        if (until < calendar.Today || until > calendar.Today.AddDays(LongestDays)) throw new Fault("bad_terms", $"有效日期需在今天到 {LongestDays} 天之內。", 422);
        if ((input.Downloads ?? 5) is < 1 or > MostDownloads) throw new Fault("bad_terms", $"下載次數需為 1 到 {MostDownloads} 次。", 422);
        return new(Organization.Text(input.Recipient ?? "", "收件人", 100), until, input.Downloads ?? 5, LevelRules.Of(version));
    }

    public ExternalLink Add(ExternalTerms terms, Version version, Guid creator, Guid? approval)
    {
        var link = new ExternalLink
        {
            ApprovalId = approval, VersionId = version.Id, CreatedById = creator, Level = terms.Level!.Value, Recipient = terms.Recipient!,
            ExpiresAt = calendar.EndOf(terms.Until!.Value), MaxDownloads = terms.Downloads!.Value, CreatedAt = calendar.Now,
        };
        db.ExternalLinks.Add(link);
        Log(creator, "link.create", version, new { link = link.Id, approval, link.Recipient, link.ExpiresAt, link.MaxDownloads });
        return link;
    }

    /// <summary>For L1. The address is shown once.</summary>
    public async Task<string> Create(Guid actor, Guid versionId, ExternalTerms input)
    {
        DemandOn();
        var version = await access.DemandContent(actor, versionId);
        await Demand(actor, version);
        if (LevelRules.Of(version) > Level.L1) throw new Fault("approval_required", "這份文件需要核准才能對外分享，請送出申請。", 403);
        var url = Address(Add(Terms(input, version), version, actor, null));
        await db.SaveChangesAsync();
        return url;
    }

    /// <summary>A new address for an approved link. The previous one stops working.</summary>
    public async Task<string> Renew(Guid actor, Guid approvalId)
    {
        DemandOn();
        if (!await access.Cases(actor).AnyAsync(a => a.Id == approvalId)) throw AccessPolicy.Missing();
        var link = await db.ExternalLinks.Include(l => l.Version.Document).SingleOrDefaultAsync(l => l.ApprovalId == approvalId) ?? throw AccessPolicy.Missing();
        if (link.CreatedById != actor) throw new Fault("forbidden", "只有申請人可以取得連結。", 403);
        if (!Live(link)) throw new Fault("link_ended", "這個連結已經到期、用完或被停用，請重新申請。");
        await Demand(actor, link.Version); // Whoever lost the document must not get at it this way.
        var url = Address(link);
        Log(actor, "link.address", link.Version, new { link = link.Id });
        await db.SaveChangesAsync();
        return url;
    }

    public async Task<IReadOnlyList<ExternalLink>> List(Guid actor, Guid documentId)
    {
        DemandOn();
        await access.Demand(actor, documentId, DocAction.Share);
        return await db.ExternalLinks.AsNoTracking().Include(l => l.Version.Document).Where(l => l.Version.DocumentId == documentId).OrderByDescending(l => l.Id).Take(200).ToListAsync();
    }

    /// <summary>Works even while sharing is switched off.</summary>
    public async Task Revoke(Guid actor, Guid id)
    {
        var link = await db.ExternalLinks.Include(l => l.Version.Document).SingleOrDefaultAsync(l => l.Id == id) ?? throw AccessPolicy.Missing();
        await access.Demand(actor, link.Version.DocumentId, DocAction.Share);
        if (link.RevokedAt is not null) return;
        link.RevokedAt = calendar.Now;
        Log(actor, "link.revoke", link.Version, new { link = link.Id });
        await db.SaveChangesAsync();
    }

    /// <summary>Null for every reason alike, so that nobody learns which addresses exist.</summary>
    /// <param name="taken">Whether this transfer has already been counted.</param>
    public async Task<ExternalLink?> Find(string? token, bool taken = false)
    {
        if (!settings.On || token is null || !Base64Url.IsValid(token, out var length) || length != TokenBytes) return null;
        var hash = SHA256.HashData(Base64Url.DecodeFromChars(token));
        var link = await db.ExternalLinks.AsNoTracking().Include(l => l.Version.Document).SingleOrDefaultAsync(l => l.TokenHash == hash);
        return link is not null && Live(link, taken) ? link : null;
    }

    /// <summary>Counts one download. False when others took the last one.</summary>
    public async Task<bool> Take(ExternalLink link)
    {
        var now = calendar.Now;
        return await db.ExternalLinks.Where(l => l.Id == link.Id && l.RevokedAt == null && l.ExpiresAt > now && l.Downloads < l.MaxDownloads)
            .ExecuteUpdateAsync(l => l.SetProperty(x => x.Downloads, x => x.Downloads + 1)) == 1;
    }

    public bool Live(ExternalLink link, bool taken = false) =>
        link.RevokedAt is null && link.ExpiresAt > calendar.Now && (taken || link.Downloads < link.MaxDownloads)
        && link.Version is { Safety: Safety.Available, Stage: not Stage.Retired, Document.DeletedAt: null } && LevelRules.Of(link.Version) <= link.Level;

    string Address(ExternalLink link)
    {
        var token = RandomNumberGenerator.GetBytes(TokenBytes);
        link.TokenHash = SHA256.HashData(token);
        return $"{settings.BaseUrl.TrimEnd('/')}/s/{Base64Url.EncodeToString(token)}";
    }

    void DemandOn() { if (!settings.On) throw AccessPolicy.Missing(); }

    void Log(Guid actor, string action, Version version, object detail) =>
        audit.Append(new(actor, action, "ok", version.Document.SpaceId, version.DocumentId, version.Id, detail));
}

/// <summary>Approval for a link to an L2 or L3 file.</summary>
public sealed class ExternalOutcome(ExternalLinkService links, ExternalSettings settings, OrganizationCalendar calendar) : IApprovalOutcome
{
    public ApprovalKind Kind => ApprovalKind.External;

    static ExternalTerms Agreed(Approval approval) => JsonSerializer.Deserialize<ExternalTerms>(approval.Terms!, PublishOutcome.Json)!;

    public Task Open(Approval approval, Version version, JsonElement? terms)
    {
        if (LevelRules.Of(version) == Level.L1) throw new Fault("not_needed", "L1 公開文件不需要核准，可以直接建立連結。", 422);
        approval.Terms = JsonSerializer.SerializeToDocument(links.Terms(PublishOutcome.Read(terms, new ExternalTerms()), version), PublishOutcome.Json);
        return Task.CompletedTask;
    }

    public async Task Check(Approval approval, Version version)
    {
        if (!settings.On) throw new Fault("external_off", "平台尚未啟用對外分享，請洽平台管理員。", 422);
        await links.Demand(approval.RequesterId, version);
        var terms = Agreed(approval);
        if (terms.Until < calendar.Today) throw new Fault("terms_expired", "申請的有效日期已過，不能核准。請退回，由申請人重新送出。");
        if (LevelRules.Of(version) > terms.Level) throw new Fault("level_raised", "這份文件的分級已提高，不能核准。請退回，由申請人重新送出。");
    }

    public Task<ApprovalState> Apply(Approval approval, Version version)
    {
        links.Add(Agreed(approval), version, approval.RequesterId, approval.Id);
        return Task.FromResult(ApprovalState.Done);
    }

    public Task Close(Approval approval, Version version) => Task.CompletedTask;
}
