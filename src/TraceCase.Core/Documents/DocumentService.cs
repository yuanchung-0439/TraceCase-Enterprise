using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Editing;
using TraceCase.Core.Governance;
using TraceCase.Core.Security;
using TraceCase.Core.Spaces;

namespace TraceCase.Core.Documents;

public sealed record DocumentChange(string Name, Guid ResponsibleId, Guid? FolderId = null, Guid? TypeId = null);
public sealed record ShareInput(PrincipalKind Kind, Guid PrincipalId, SpaceRole Role, DateTimeOffset? ExpiresAt = null);

public sealed class DocumentService(TraceDb db, AccessPolicy access, SpaceService spaces, Publishing publishing, CheckOutService checkOuts, LevelPolicies policies, AuditLog audit, TimeProvider clock)
{
    public async Task Update(Guid actor, Guid id, uint revision, DocumentChange change)
    {
        var document = await access.Demand(actor, id, DocAction.Edit);
        Organization.Match(document.Revision, revision);
        var manages = await access.RoleOn(actor, id) == SpaceRole.Manager;
        var name = FileNames.Clean(change.Name);
        FileNames.SameType(document.Name, name);
        if ((name, change.FolderId, change.TypeId) != (document.Name, document.FolderId, document.TypeId)) await checkOuts.DemandEditable(actor, id);
        if (change.TypeId != document.TypeId)
        {
            await Retention.DemandFree(db, id);
            await Retention.DemandNotShorter(db, document, change.TypeId);
            if (change.TypeId is { } type && !await db.DocumentTypes.AnyAsync(t => t.Id == type && t.Active)) throw DocumentTypes.Missing();
            // Viewers would see drafts, or lose the version they rely on.
            if (!manages && await db.Versions.AnyAsync(v => v.DocumentId == id && v.Stage >= Stage.Approved))
                throw new Fault("wider_access", "這份文件已經發布過，變更類型會影響誰看得到哪一版。請由空間管理者變更。", 403);
        }

        var audienceChanges = false;
        if (change.FolderId != document.FolderId)
        {
            if (change.FolderId is { } to && !await db.Folders.AnyAsync(f => f.Id == to && f.SpaceId == document.SpaceId))
                throw new Fault("folder_missing", "找不到指定的資料夾。", 422);
            audienceChanges = await Root(document.FolderId) != await Root(change.FolderId);
            if (audienceChanges && !manages) throw SpaceService.WiderAccess();
            await access.DemandPlace(actor, document.SpaceId, change.FolderId, SpaceRole.Editor);
        }
        if (change.ResponsibleId != document.ResponsibleId && !manages && actor != document.ResponsibleId) throw AccessPolicy.Forbidden();
        if ((change.ResponsibleId != document.ResponsibleId || audienceChanges)
            && !(await access.RoleIn(change.ResponsibleId, document.SpaceId, change.FolderId) >= SpaceRole.Editor))
            throw new Fault("responsible_access", "責任人必須在這個位置有編輯權限，請改選其他人。", 422);
        await CheckName(document, name, change.FolderId);

        var before = new { document.Name, document.FolderId, document.ResponsibleId, document.TypeId };
        (document.Name, document.FolderId, document.ResponsibleId, document.TypeId, document.UpdatedAt) =
            (name, change.FolderId, change.ResponsibleId, change.TypeId, clock.GetUtcNow());
        if (before.TypeId != change.TypeId) await Reviews.Plan(db, document, await access.InForce(id).MaxAsync(v => v.EffectiveOn));
        // Without a type, readers go by the newest version.
        if (before.TypeId is not null && change.TypeId is null && document.CurrentVersion is { } number)
            await publishing.Settle(await db.Versions.Include(v => v.Document).SingleAsync(v => v.DocumentId == id && v.Number == number));
        Log(actor, "document.update", document, new { before, after = change with { Name = name } });
        await db.SaveChangesAsync();
    }

    Task<Guid?> Root(Guid? folder) => db.Folders.Where(f => f.Id == folder).Select(f => f.AccessRootId).SingleOrDefaultAsync();

    async Task CheckName(Document document, string name, Guid? folder)
    {
        if (await db.Documents.AnyAsync(d => d.Id != document.Id && d.SpaceId == document.SpaceId && d.FolderId == folder && d.DeletedAt == null
                && d.Name.ToLower() == name.ToLower()))
            throw new Fault("name_exists", "這個位置已有同名文件，請改用其他名稱或位置。");
    }

    public async Task Delete(Guid actor, Guid id)
    {
        var document = await access.Demand(actor, id, DocAction.Edit);
        await checkOuts.DemandEditable(actor, id);
        await Retention.DemandDeletable(db, document);
        document.DeletedAt = clock.GetUtcNow();
        Log(actor, "document.delete", document);
        await db.SaveChangesAsync();
    }

    public async Task Restore(Guid actor, Guid id)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {id} for update");
        var document = await (await access.Restorable(actor)).SingleOrDefaultAsync(d => d.Id == id) ?? throw AccessPolicy.Missing();
        await DestroyOutcome.DemandStaying(db, id);
        await CheckName(document, document.Name, document.FolderId);
        document.DeletedAt = null;
        Log(actor, "document.restore", document);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task<Grant> Share(Guid actor, Guid id, ShareInput input)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        // Waits for a release in progress, which may raise the level and suspend every share.
        await db.Database.ExecuteSqlAsync($"select 1 from documents where id = {id} for update");
        var document = await access.Demand(actor, id, DocAction.Share);
        if (document.CurrentVersion is null) throw AccessPolicy.NotReady();
        if (input.Role == SpaceRole.Manager) throw new Fault("share_role", "分享只能給予檢視或編輯權限。", 422);
        if (input.Kind == PrincipalKind.Person && input.PrincipalId == actor) throw new Fault("self_share", "你已經可以使用這份文件，不需要分享給自己。", 403);
        await spaces.Principal(input.Kind, input.PrincipalId);
        spaces.CheckExpiry(input.ExpiresAt);
        var manages = await access.RoleOn(actor, id) == SpaceRole.Manager;
        if (!manages && !await access.Reaches(input.Kind, input.PrincipalId, document.SpaceId, document.FolderId))
            throw new Fault("share_outside_space", "對方目前看不到這個位置的文件，請由空間管理者分享。", 403);

        var grant = await db.Grants.SingleOrDefaultAsync(g => g.DocumentId == id && g.Kind == input.Kind && g.PrincipalId == input.PrincipalId);
        if (grant is { SuspendedAt: not null }) throw new Fault("share_suspended", "這項分享因文件分級提高而暫停，請由文件責任人確認後恢復。");
        if (grant is null) db.Grants.Add(grant = new() { SpaceId = document.SpaceId, DocumentId = id, Kind = input.Kind, PrincipalId = input.PrincipalId, Role = input.Role });
        // Only a manager's decision may outlive the other person's membership.
        (grant.Role, grant.ExpiresAt, grant.MembersOnly) = (input.Role, input.ExpiresAt?.ToUniversalTime(), !manages);
        Log(actor, "share.set", document, SpaceService.Describe(grant));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return grant;
    }

    /// <summary>The level went up, so the person who answers for the document confirms who still needs it.</summary>
    public async Task Resume(Guid actor, Guid grantId)
    {
        var grant = await db.Grants.SingleOrDefaultAsync(g => g.Id == grantId && g.DocumentId != null) ?? throw AccessPolicy.Missing();
        var document = await access.Demand(actor, grant.DocumentId!.Value, DocAction.Read);
        if (document.ResponsibleId != actor) throw new Fault("responsible_only", "只有文件責任人可以恢復暫停的分享。", 403);
        grant.SuspendedAt = null;
        Log(actor, "share.resume", document, SpaceService.Describe(grant));
        await db.SaveChangesAsync();
    }

    /// <summary>Checked when the link is made, when it is used, and again while the file is being sent.</summary>
    /// <param name="pass">The approval whose pass this transfer has already spent.</param>
    public async Task<Version> DemandDownload(Guid actor, Guid versionId, string? purpose, Guid? pass = null)
    {
        var version = await access.DemandContent(actor, versionId);
        if (await access.OnlyDeciding(actor, version.DocumentId))
            throw ReadingOnly();
        var level = LevelRules.Of(version);
        if (level == Level.L5) throw TopLevel();
        switch (await policies.Download(level))
        {
            case DownloadRule.Approval when !await (pass is null ? Passes(actor, versionId) : db.DownloadPasses.Where(p => p.ApprovalId == pass && p.PersonId == actor && p.VersionId == versionId)).AnyAsync():
                throw ApprovalRequired(level);
            case DownloadRule.Purpose when string.IsNullOrWhiteSpace(purpose):
                throw new Fault("purpose_required", $"這是 {level} 文件，請填寫下載用途。", 422);
        }
        return version;
    }

    IQueryable<DownloadPass> Passes(Guid actor, Guid versionId)
    {
        var now = clock.GetUtcNow();
        return db.DownloadPasses.Where(p => p.PersonId == actor && p.VersionId == versionId && p.UsedAt == null && p.Until > now);
    }

    /// <summary>Takes the pass for one transfer. Null when this file needs none. Of two transfers at once, one gets it.</summary>
    public async Task<Guid?> Spend(Guid actor, Version version)
    {
        var level = LevelRules.Of(version);
        if (await policies.Download(level) != DownloadRule.Approval) return null;
        var now = clock.GetUtcNow();
        foreach (var id in await Passes(actor, version.Id).OrderBy(p => p.Until).Select(p => p.ApprovalId).ToListAsync())
            if (await Passes(actor, version.Id).Where(p => p.ApprovalId == id).ExecuteUpdateAsync(p => p.SetProperty(x => x.UsedAt, now)) == 1) return id;
        throw ApprovalRequired(level);
    }

    static Fault ApprovalRequired(Level level) => new("approval_required", $"{level} 文件需要核准才能下載。請先申請下載，核准後可在期限內下載一次。", 403);
    public static Fault TopLevel() => new("l5_not_available", "L5 極機密文件不提供下載，只能線上預覽。", 403);
    public static Fault ReadingOnly() => new("reading_only", "簽核期間只能線上閱讀這份文件，不能下載。", 403);

    void Log(Guid actor, string action, Document document, object? detail = null) =>
        audit.Append(new(actor, action, "ok", document.SpaceId, document.Id, Detail: detail));
}
