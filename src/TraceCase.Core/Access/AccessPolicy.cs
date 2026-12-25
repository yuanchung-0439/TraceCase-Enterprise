using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Discussion;
using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Access;

/// <summary>The one version of a document that a person gets when they open it, with what a search needs to know about both.</summary>
public sealed class Shown
{
    public Guid DocumentId { get; init; }
    public Guid VersionId { get; init; }
    public required string Name { get; init; }
    public Guid SpaceId { get; init; }
    public Guid? TypeId { get; init; }
    public Guid ResponsibleId { get; init; }
    public Level Level { get; init; }
    public Level? VersionLevel { get; init; }
    public int Number { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public enum DocAction { Read, Edit, Share, ShareOutsideSpace, Manage }

/// <summary>
/// The only place that decides who may do what with a document. Lists, previews, downloads and
/// edits all start here, so a list can never show something that opening it would refuse.
/// </summary>
public sealed class AccessPolicy(TraceDb db, OrganizationCalendar calendar)
{
    /// <summary>Documents this person may at least read. Compose filters and paging on top.</summary>
    public async Task<IQueryable<Document>> Visible(Guid personId) => Readable(await Standing(personId), Known(personId, false)).Select(r => r.Document);

    /// <summary>The recycle bin: deleted documents this person may put back.</summary>
    public async Task<IQueryable<Document>> Restorable(Guid personId) =>
        Reaches(await Standing(personId), Known(personId, true)).Where(r => r.Role >= SpaceRole.Editor).Select(r => r.Document);

    /// <summary>
    /// Viewers see the current version, or the one in force when the document is controlled. Editors also see
    /// older ones. Unreleased ones stay with the people behind them. A signer sees the one they decide about.
    /// </summary>
    public async Task<IQueryable<Version>> Versions(Guid personId, Document document, SpaceRole role)
    {
        var (inForce, placed, deciding) = (InForce(document.Id), !await OnlyDeciding(personId, document.Id), Reading(personId));
        return db.Versions.Where(v => v.DocumentId == document.Id
            && (v.UploadedById == personId || document.ResponsibleId == personId || db.VersionEditors.Any(e => e.VersionId == v.Id && e.PersonId == personId)
                || v.Safety == Safety.Available && (role >= SpaceRole.Editor || deciding.Any(a => a.VersionId == v.Id)
                    || placed && v.Number == (document.TypeId == null ? document.CurrentVersion : inForce.Max(x => (int?)x.Number)))));
    }

    /// <summary>
    /// The version each document opens with: the newest one for editors, the one in force for readers of a controlled
    /// document. Nothing when that version is not one <see cref="Versions"/> would give them.
    /// </summary>
    public async Task<IQueryable<Shown>> Shown(Guid personId)
    {
        var inForce = db.Versions.Where(Lifecycle.InForce(calendar.Today));
        var (standing, deciding) = (await Standing(personId), Reading(personId));
        return
            from r in Reaches(standing, Known(personId, false))
            join v in db.Versions.Where(v => v.Safety == Safety.Available) on r.Document.Id equals v.DocumentId
            let d = r.Document
            let released = inForce.Where(x => x.DocumentId == d.Id).Max(x => (int?)x.Number)
            where d.TypeId == null || r.Role >= SpaceRole.Editor
                ? v.Number == d.CurrentVersion && (r.Role != null || standing.Asked.Contains(d.Id) && deciding.Any(a => a.VersionId == v.Id))
                : v.Number == (released ?? d.CurrentVersion) && (r.Role != null && (released != null || d.ResponsibleId == personId || v.UploadedById == personId)
                    || standing.Asked.Contains(d.Id) && deciding.Any(a => a.VersionId == v.Id))
            select new Shown
            {
                DocumentId = d.Id, VersionId = v.Id, Name = d.Name, SpaceId = d.SpaceId, TypeId = d.TypeId, ResponsibleId = d.ResponsibleId,
                Level = d.Level, VersionLevel = v.Level, Number = v.Number, UpdatedAt = d.UpdatedAt,
            };
    }

    /// <summary>Pages were drawn for the level the version had. When the document was raised to L3 or above since, less may be shown.</summary>
    public static readonly Expression<Func<Version, bool>> PreviewAllowed = v => v.Document.Level < Level.L3 || v.Level >= v.Document.Level;
    static readonly Func<Version, bool> previewAllowed = PreviewAllowed.Compile();

    public static void DemandPreview(Version version)
    {
        if (!previewAllowed(version)) throw new Fault("level_raised", "這份文件的分級已提高，舊版的預覽不再提供。請改看最新版本。", 403);
    }

    /// <summary>Versions of a controlled document whose day has come. The highest number is the one to read.</summary>
    public IQueryable<Version> InForce(Guid documentId) =>
        db.Versions.Where(v => v.DocumentId == documentId).Where(Lifecycle.InForce(calendar.Today));

    /// <summary>
    /// Versions whose discussion this person may follow. Viewers of a controlled document only learn what was said
    /// about versions that were in force. Signers have their own place for remarks, so a case alone opens nothing here.
    /// </summary>
    public async Task<IQueryable<Version>> Discussable(Guid personId)
    {
        var (placed, today) = (Placed(await Standing(personId), Known(personId, false)), calendar.Today);
        return db.Versions.Where(v => placed.Any(r => r.Document.Id == v.DocumentId
            && (r.Role >= SpaceRole.Editor || v.Document.TypeId == null || v.Document.ResponsibleId == personId || v.UploadedById == personId
                || v.Stage >= Stage.Approved && v.EffectiveOn <= today && (v.RetiredOn == null || v.RetiredOn >= v.EffectiveOn))));
    }

    public async Task<IQueryable<Comment>> Comments(Guid personId)
    {
        var versions = await Discussable(personId);
        return db.Comments.Where(c => versions.Any(v => v.Id == c.VersionId));
    }

    /// <summary>A version whose content this person may open now. Never tracked, so a repeated check sees new facts.</summary>
    public async Task<Version> DemandContent(Guid personId, Guid versionId)
    {
        var document = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => db.Versions.Any(v => v.Id == versionId && v.DocumentId == d.Id)) ?? throw Missing();
        var role = await RoleOn(personId, document.Id) ?? throw Missing();
        var version = await (await Versions(personId, document, role)).AsNoTracking().Include(v => v.Document).SingleOrDefaultAsync(v => v.Id == versionId) ?? throw Missing();
        return version.Safety == Safety.Available ? version : throw NotReady();
    }

    /// <summary>Whether this person reads the document only because they are deciding about it now.</summary>
    public async Task<bool> OnlyDeciding(Guid personId, Guid documentId) => !await Placed(await Standing(personId), db.Documents.Where(d => d.Id == documentId)).AnyAsync();

    /// <summary>Cases this person takes part in. Records staff see all of them and administrators the failed ones, but not the files.</summary>
    public IQueryable<Approval> Cases(Guid personId)
    {
        var deciding = Deciding(personId);
        return db.Approvals.Where(a => a.RequesterId == personId || deciding.Any(d => d.Id == a.Id) || a.Signatures.Any(s => s.PersonId == personId)
            || a.Steps.Any(s => s.Seats.Any(x => x.PersonId == personId || x.Decisions.Any(d => d.PersonId == personId)))
            || db.People.Any(p => p.Id == personId && ((p.Duties & Duty.Records) != 0 || a.State == ApprovalState.Failed && (p.Duties & Duty.PlatformAdmin) != 0)));
    }

    /// <summary>Cases whose current step this person belongs to, or stands in for today. It gives reading until the step ends.</summary>
    public IQueryable<Approval> Deciding(Guid personId)
    {
        var absent = StandsInFor(personId, null);
        return db.Approvals.Where(a => a.State == ApprovalState.Open && a.RequesterId != personId && db.People.Any(p => p.Id == personId && p.Active)
            && a.Steps.Any(s => s.Order == a.CurrentStep && s.Seats.Any(x => x.ReplacedById == null && (x.PersonId == personId
                || absent.Contains(x.PersonId) && (s.Duty == null || db.People.Any(p => p.Id == personId && (p.Duties & s.Duty) != 0))))));
    }

    /// <summary>Deciding whether a document may be destroyed is no reason to read it.</summary>
    IQueryable<Approval> Reading(Guid personId) => Deciding(personId).Where(a => a.Kind != ApprovalKind.Destroy).Concat(Signing(personId));

    /// <summary>Cases where this person is the next to sign the PDF with their own card.</summary>
    public IQueryable<Approval> Signing(Guid personId) =>
        db.Approvals.Where(a => a.State == ApprovalState.Signing && db.People.Any(p => p.Id == personId && p.Active)
            && a.Signatures.Any(s => s.PersonId == personId && s.SignedAt == null && !a.Signatures.Any(x => x.SignedAt == null && x.Order < s.Order)));

    /// <summary>For ending a document that is archived or in the bin. Only a manager of its place may ask.</summary>
    public async Task<Document> DemandEnding(Guid personId, Guid documentId)
    {
        var known = Known(personId, null).Where(d => d.Id == documentId);
        var role = await Reaches(await Standing(personId), known).Select(r => r.Role).SingleOrDefaultAsync() ?? throw Missing();
        return role == SpaceRole.Manager ? await db.Documents.SingleAsync(d => d.Id == documentId) : throw Forbidden();
    }

    /// <summary>People who named this person as their delegate for today. A duty cannot be passed to someone without it.</summary>
    public IQueryable<Guid> StandsInFor(Guid personId, Duty? duty)
    {
        var today = calendar.Today;
        return db.Delegations.Where(d => d.DelegateId == personId && d.From <= today && d.To >= today && db.People.Any(p => p.Id == d.PersonId && p.Active)
            && (duty == null || db.People.Any(p => p.Id == personId && (p.Duties & duty) != 0))).Select(d => d.PersonId);
    }

    /// <summary>What the interface may offer. The server still checks every request.</summary>
    public static string[] Actions(SpaceRole role, Document document, bool onlyDeciding = false)
    {
        var released = document.CurrentVersion is not null;
        return [.. new (string Name, bool Allowed)[]
        {
            ("read", true), ("download", released && !onlyDeciding), ("edit", role >= SpaceRole.Editor && document.ArchivedAt is null), ("share", released && role >= SpaceRole.Editor),
            ("shareOutside", released && role >= SpaceRole.Manager), ("manage", role >= SpaceRole.Manager),
        }.Where(a => a.Allowed).Select(a => a.Name)];
    }

    /// <summary>Whether everyone behind this principal can already read what is in the place.</summary>
    public async Task<bool> Reaches(PrincipalKind kind, Guid principalId, Guid spaceId, Guid? folderId)
    {
        if (kind == PrincipalKind.Person) return await RoleIn(principalId, spaceId, folderId) is not null;
        var root = db.Folders.Where(f => f.Id == folderId && f.SpaceId == spaceId).Select(f => f.AccessRootId).FirstOrDefault();
        var above = db.Database.SqlQuery<Guid>($"""
            select t.id as "Value" from (
                with recursive up(id) as (
                    select {principalId}::uuid
                    union
                    select d.parent_id from departments d join up on d.id = up.id where d.parent_id is not null)
                select id from up) t
            """);
        var now = calendar.Now;
        return await db.Grants.AnyAsync(g => g.SpaceId == spaceId && g.DocumentId == null && g.FolderId == root
            && (g.ExpiresAt == null || g.ExpiresAt > now)
            && (g.Kind == PrincipalKind.Department && above.Contains(g.PrincipalId)
                || g.Kind == PrincipalKind.DepartmentManagers && kind == g.Kind && g.PrincipalId == principalId));
    }

    /// <summary>The strongest role in a place, or null when the person has none there.</summary>
    public Task<SpaceRole?> RoleIn(Guid personId, Guid spaceId, Guid? folderId)
    {
        var root = db.Folders.Where(f => f.Id == folderId && f.SpaceId == spaceId).Select(f => f.AccessRootId).FirstOrDefault();
        return Held(personId)
            .Where(g => g.SpaceId == spaceId && g.DocumentId == null
                && (g.FolderId == root || g.FolderId == null && g.Role == SpaceRole.Manager))
            .MaxAsync(g => (SpaceRole?)g.Role);
    }

    public async Task<SpaceRole?> RoleOn(Guid personId, Guid documentId) =>
        await Readable(await Standing(personId), Known(personId, false).Where(d => d.Id == documentId)).Select(r => r.Role ?? SpaceRole.Viewer).Select(r => (SpaceRole?)r).SingleOrDefaultAsync();

    /// <summary>Hides what the person may not see, and explains what they see but may not do.</summary>
    public async Task<Document> Demand(Guid personId, Guid documentId, DocAction action)
    {
        var role = await RoleOn(personId, documentId) ?? throw Missing();
        if (role < Needed(action)) throw Forbidden();
        var document = await db.Documents.SingleAsync(d => d.Id == documentId);
        if (action == DocAction.Edit && document.ArchivedAt is not null) throw new Fault("archived", "這份文件已經封存，只能閱讀。需要修改時，請空間管理者先解除封存。");
        return document;
    }

    /// <summary>Hides spaces where the person has no role at all, not even in one folder.</summary>
    public async Task DemandSpace(Guid personId, Guid spaceId)
    {
        if (!await Held(personId).AnyAsync(g => g.SpaceId == spaceId && g.DocumentId == null)) throw Missing();
    }

    public async Task<SpaceRole> DemandPlace(Guid personId, Guid spaceId, Guid? folderId, SpaceRole needed)
    {
        var role = await RoleIn(personId, spaceId, folderId) ?? throw Missing();
        return role >= needed ? role : throw Forbidden();
    }

    public static SpaceRole Needed(DocAction action) => action switch
    {
        DocAction.Read => SpaceRole.Viewer,
        DocAction.Edit or DocAction.Share => SpaceRole.Editor,
        _ => SpaceRole.Manager,
    };

    public static Fault Missing() => new("not_found", "找不到這個項目，或你沒有檢視權限。", 404);
    public static Fault NotReady() => new("not_ready", "這個版本尚未通過安全檢測，暫時不能開啟、下載或分享。");
    public static Fault Forbidden() => new("forbidden", "你目前的角色不能執行這個動作，請洽空間管理者。", 403);

    /// <summary>Grants in force for this person, through themselves or a position held today.</summary>
    public IQueryable<Grant> Held(Guid personId)
    {
        var (now, today) = (calendar.Now, calendar.Today);
        var seats = db.Positions.Where(p => p.PersonId == personId && p.From <= today && (p.To == null || p.To >= today));
        // UNION, not UNION ALL, so a damaged tree cannot loop forever.
        var above = db.Database.SqlQuery<Guid>($"""
            select t.id as "Value" from (
                with recursive up(id) as (
                    select department_id from positions
                    where person_id = {personId} and "from" <= {today} and ("to" is null or "to" >= {today})
                    union
                    select d.parent_id from departments d join up on d.id = up.id where d.parent_id is not null)
                select id from up) t
            """);
        var valid = db.Grants.Where(g => g.SuspendedAt == null && (g.ExpiresAt == null || g.ExpiresAt > now) && db.People.Any(p => p.Id == personId && p.Active));
        // Three lookups and not one with "or", which the database can only answer by reading every grant there is.
        return valid.Where(g => g.Kind == PrincipalKind.Person && g.PrincipalId == personId)
            .Concat(valid.Where(g => g.Kind == PrincipalKind.Department && above.Contains(g.PrincipalId)))
            .Concat(valid.Where(g => g.Kind == PrincipalKind.DepartmentManagers && seats.Any(p => p.IsManager && p.DepartmentId == g.PrincipalId)));
    }

    /// <summary>Before a version passes inspection, only the people behind it know the document exists.</summary>
    IQueryable<Document> Known(Guid personId, bool? deleted) =>
        db.Documents.Where(d => d.DestroyedAt == null && (deleted == null || deleted == (d.DeletedAt != null))
            && (d.CurrentVersion != null || d.ResponsibleId == personId || db.Versions.Any(v => v.DocumentId == d.Id && v.UploadedById == personId)));

    /// <summary>
    /// What this person's grants open, read once per question. With the places and documents at hand the database goes
    /// straight to them. Asked to work them out along the way, it reads every document several times.
    /// </summary>
    sealed record Holdings(Guid PersonId, Guid[] Near, ILookup<SpaceRole, Guid> Spaces, ILookup<SpaceRole, Guid> Folders, ILookup<SpaceRole, Guid> Shares, ILookup<SpaceRole, Guid> MemberShares, Guid[] Asked);

    // shortcut: one id for every document shared with this person or their department, about 2 MB for 100,000. Share folders or spaces when it passes that.
    async Task<Holdings> Standing(Guid personId)
    {
        var held = await Held(personId).Select(g => new { g.SpaceId, g.FolderId, g.DocumentId, g.Role, g.MembersOnly }).Distinct().ToListAsync();
        return new(personId, [.. held.Where(g => g.DocumentId is null).Select(g => g.SpaceId).Distinct()],
            held.Where(g => g.DocumentId is null && g.FolderId is null).ToLookup(g => g.Role, g => g.SpaceId),
            held.Where(g => g.DocumentId is null && g.FolderId is not null).ToLookup(g => g.Role, g => g.FolderId!.Value),
            held.Where(g => g.DocumentId is not null && !g.MembersOnly).ToLookup(g => g.Role, g => g.DocumentId!.Value),
            held.Where(g => g.DocumentId is not null && g.MembersOnly).ToLookup(g => g.Role, g => g.DocumentId!.Value),
            await Reading(personId).Select(a => a.DocumentId).Distinct().ToArrayAsync());
    }

    // Set through properties because EF cannot filter on a value passed to a constructor.
    sealed class Reach
    {
        public required Document Document { get; init; }
        /// <summary>Null when only a case to decide leads here.</summary>
        public SpaceRole? Role { get; init; }
    }

    /// <summary>Through a place or a share, or for as long as this person has to decide about it.</summary>
    IQueryable<Reach> Readable(Holdings held, IQueryable<Document> documents) => Placed(held, documents, held.Asked);

    /// <summary>Until a controlled document has a version in force, viewers do not know it exists.</summary>
    IQueryable<Reach> Placed(Holdings held, IQueryable<Document> documents, params Guid[] asked)
    {
        var (inForce, me) = (db.Versions.Where(Lifecycle.InForce(calendar.Today)), held.PersonId);
        return Reaches(held, documents).Where(r => r.Role >= SpaceRole.Editor || asked.Contains(r.Document.Id)
            || r.Role != null && (r.Document.TypeId == null || r.Document.ResponsibleId == me
                || db.Versions.Any(v => v.DocumentId == r.Document.Id && v.UploadedById == me) || inForce.Any(v => v.DocumentId == r.Document.Id)));
    }

    /// <summary>Same rule as <see cref="RoleIn"/> for the document's place, plus its own shares. Each document comes once, with the strongest role.</summary>
    IQueryable<Reach> Reaches(Holdings held, IQueryable<Document> documents)
    {
        Guid[] Of(ILookup<SpaceRole, Guid> from, SpaceRole role) => [.. from[role]];
        Guid[] All(ILookup<SpaceRole, Guid> from) => [.. from.SelectMany(g => g).Distinct()];
        var (manages, edits, views) = (Of(held.Spaces, SpaceRole.Manager), Of(held.Spaces, SpaceRole.Editor), Of(held.Spaces, SpaceRole.Viewer));
        var (folderManages, folderEdits, folderViews) = (Of(held.Folders, SpaceRole.Manager), Of(held.Folders, SpaceRole.Editor), Of(held.Folders, SpaceRole.Viewer));
        var (sharedManages, sharedEdits, sharedViews) = (Of(held.Shares, SpaceRole.Manager), Of(held.Shares, SpaceRole.Editor), Of(held.Shares, SpaceRole.Viewer));
        var (memberManages, memberEdits, memberViews) = (Of(held.MemberShares, SpaceRole.Manager), Of(held.MemberShares, SpaceRole.Editor), Of(held.MemberShares, SpaceRole.Viewer));
        var (near, spaces, folders) = (held.Near, All(held.Spaces), All(held.Folders));
        Guid[] named = [.. All(held.Shares), .. All(held.MemberShares), .. held.Asked];
        return
            from d in documents
            join f in db.Folders on d.FolderId equals f.Id into at
            from f in at.DefaultIfEmpty()
            let root = f.AccessRootId
            // Wider than the roles below on purpose: only what the indexes of documents can answer.
            where near.Contains(d.SpaceId) || named.Contains(d.Id)
            let member = manages.Contains(d.SpaceId) || (root == null ? spaces.Contains(d.SpaceId) : folders.Contains(root.Value))
            select new Reach
            {
                Document = d,
                Role = manages.Contains(d.SpaceId) || root != null && folderManages.Contains(root.Value) || sharedManages.Contains(d.Id) || member && memberManages.Contains(d.Id) ? SpaceRole.Manager
                    : root == null && edits.Contains(d.SpaceId) || root != null && folderEdits.Contains(root.Value) || sharedEdits.Contains(d.Id) || member && memberEdits.Contains(d.Id) ? SpaceRole.Editor
                    : root == null && views.Contains(d.SpaceId) || root != null && folderViews.Contains(root.Value) || sharedViews.Contains(d.Id) || member && memberViews.Contains(d.Id) ? SpaceRole.Viewer
                    : null,
            };
    }
}
