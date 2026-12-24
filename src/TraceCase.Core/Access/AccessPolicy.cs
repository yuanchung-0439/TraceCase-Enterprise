using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Discussion;
using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Access;

/// <summary>The one version of a document that a person gets when they open it.</summary>
public sealed class Shown
{
    public Guid DocumentId { get; init; }
    public Guid VersionId { get; init; }
}

public enum DocAction { Read, Edit, Share, ShareOutsideSpace, Manage }

/// <summary>
/// The only place that decides who may do what with a document. Lists, previews, downloads and
/// edits all start here, so a list can never show something that opening it would refuse.
/// </summary>
public sealed class AccessPolicy(TraceDb db, OrganizationCalendar calendar)
{
    /// <summary>Documents this person may at least read. Compose filters and paging on top.</summary>
    public IQueryable<Document> Visible(Guid personId)
    {
        var reaches = Readable(personId);
        return Candidates(personId, false).Where(d => reaches.Any(r => r.DocumentId == d.Id));
    }

    /// <summary>The recycle bin: deleted documents this person may put back.</summary>
    public IQueryable<Document> Restorable(Guid personId)
    {
        var reaches = Reaches(personId);
        return Candidates(personId, true).Where(d => reaches.Any(r => r.DocumentId == d.Id && r.Role >= SpaceRole.Editor));
    }

    /// <summary>
    /// Viewers see the current version, or the one in force when the document is controlled. Editors also see
    /// older ones. Unreleased ones stay with the people behind them. A signer sees the one they decide about.
    /// </summary>
    public IQueryable<Version> Versions(Guid personId, Document document, SpaceRole role)
    {
        var (inForce, placed, deciding) = (InForce(document.Id), Placed(personId), Reading(personId));
        return db.Versions.Where(v => v.DocumentId == document.Id
            && (v.UploadedById == personId || document.ResponsibleId == personId || db.VersionEditors.Any(e => e.VersionId == v.Id && e.PersonId == personId)
                || v.Safety == Safety.Available && (role >= SpaceRole.Editor || deciding.Any(a => a.VersionId == v.Id)
                    || placed.Any(r => r.DocumentId == document.Id)
                        && v.Number == (document.TypeId == null ? document.CurrentVersion : inForce.Max(x => (int?)x.Number)))));
    }

    /// <summary>
    /// The version each document opens with: the newest one for editors, the one in force for readers of a controlled
    /// document. Nothing when that version is not one <see cref="Versions"/> would give them.
    /// </summary>
    public IQueryable<Shown> Shown(Guid personId)
    {
        var inForce = db.Versions.Where(Lifecycle.InForce(calendar.Today));
        var (placed, deciding) = (Placed(personId), Reading(personId));
        // Grouped first, so the database works out the places once and not again for every document.
        var held =
            from r in placed.GroupBy(r => r.DocumentId).Select(g => new { DocumentId = g.Key, Role = g.Max(r => r.Role) })
            join d in Candidates(personId, false) on r.DocumentId equals d.Id
            join v in db.Versions.Where(v => v.Safety == Safety.Available) on d.Id equals v.DocumentId
            where d.TypeId == null || r.Role >= SpaceRole.Editor
                ? v.Number == d.CurrentVersion
                : v.Number == (inForce.Where(x => x.DocumentId == d.Id).Max(x => (int?)x.Number) ?? d.CurrentVersion)
                    && (d.ResponsibleId == personId || v.UploadedById == personId || inForce.Any(x => x.Id == v.Id))
            select new Shown { DocumentId = d.Id, VersionId = v.Id };
        var asked =
            from v in db.Versions.Where(v => v.Safety == Safety.Available && deciding.Any(a => a.VersionId == v.Id))
            join d in Candidates(personId, false) on v.DocumentId equals d.Id
            where !placed.Any(r => r.DocumentId == d.Id)
                && v.Number == (d.TypeId == null ? d.CurrentVersion : inForce.Where(x => x.DocumentId == d.Id).Max(x => (int?)x.Number) ?? d.CurrentVersion)
            select new Shown { DocumentId = d.Id, VersionId = v.Id };
        return held.Concat(asked);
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
    public IQueryable<Version> Discussable(Guid personId)
    {
        var (known, placed, today) = (Candidates(personId, false), Placed(personId), calendar.Today);
        return db.Versions.Where(v => known.Any(d => d.Id == v.DocumentId) && placed.Any(r => r.DocumentId == v.DocumentId
            && (r.Role >= SpaceRole.Editor || v.Document.TypeId == null || v.Document.ResponsibleId == personId || v.UploadedById == personId
                || v.Stage >= Stage.Approved && v.EffectiveOn <= today && (v.RetiredOn == null || v.RetiredOn >= v.EffectiveOn))));
    }

    public IQueryable<Comment> Comments(Guid personId)
    {
        var versions = Discussable(personId);
        return db.Comments.Where(c => versions.Any(v => v.Id == c.VersionId));
    }

    /// <summary>A version whose content this person may open now. Never tracked, so a repeated check sees new facts.</summary>
    public async Task<Version> DemandContent(Guid personId, Guid versionId)
    {
        var document = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => db.Versions.Any(v => v.Id == versionId && v.DocumentId == d.Id)) ?? throw Missing();
        var role = await RoleOn(personId, document.Id) ?? throw Missing();
        var version = await Versions(personId, document, role).AsNoTracking().Include(v => v.Document).SingleOrDefaultAsync(v => v.Id == versionId) ?? throw Missing();
        return version.Safety == Safety.Available ? version : throw NotReady();
    }

    /// <summary>Whether this person reads the document only because they are deciding about it now.</summary>
    public async Task<bool> OnlyDeciding(Guid personId, Guid documentId) => !await Placed(personId).AnyAsync(r => r.DocumentId == documentId);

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
        var known = Candidates(personId, true).Concat(Candidates(personId, false));
        var role = await Reaches(personId).Where(r => r.DocumentId == documentId && known.Any(d => d.Id == documentId)).MaxAsync(r => (SpaceRole?)r.Role) ?? throw Missing();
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

    public Task<SpaceRole?> RoleOn(Guid personId, Guid documentId)
    {
        var readable = Candidates(personId, false);
        return Readable(personId).Where(r => r.DocumentId == documentId && readable.Any(d => d.Id == documentId))
            .MaxAsync(r => (SpaceRole?)r.Role);
    }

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
        return db.Grants.Where(g => g.SuspendedAt == null && (g.ExpiresAt == null || g.ExpiresAt > now)
            && db.People.Any(p => p.Id == personId && p.Active)
            && (g.Kind == PrincipalKind.Person && g.PrincipalId == personId
                || g.Kind == PrincipalKind.Department && above.Contains(g.PrincipalId)
                || g.Kind == PrincipalKind.DepartmentManagers && seats.Any(p => p.IsManager && p.DepartmentId == g.PrincipalId)));
    }

    /// <summary>Before a version passes inspection, only the people behind it know the document exists.</summary>
    IQueryable<Document> Candidates(Guid personId, bool deleted) =>
        db.Documents.Where(d => d.DestroyedAt == null && (deleted ? d.DeletedAt != null : d.DeletedAt == null)).Where(d => d.CurrentVersion != null || d.ResponsibleId == personId
            || db.Versions.Any(v => v.DocumentId == d.Id && v.UploadedById == personId));

    // Set through properties because EF cannot filter on a value passed to a constructor.
    sealed class Reach
    {
        public Guid DocumentId { get; init; }
        public SpaceRole Role { get; init; }
    }

    /// <summary>Through a place or a share, or for as long as this person has to decide about it.</summary>
    IQueryable<Reach> Readable(Guid personId) =>
        Placed(personId).Concat(Reading(personId).Select(a => new Reach { DocumentId = a.DocumentId, Role = SpaceRole.Viewer }));

    /// <summary>Until a controlled document has a version in force, viewers do not know it exists.</summary>
    IQueryable<Reach> Placed(Guid personId)
    {
        var inForce = db.Versions.Where(Lifecycle.InForce(calendar.Today));
        return
            from r in Reaches(personId)
            join d in db.Documents on r.DocumentId equals d.Id
            where r.Role >= SpaceRole.Editor || d.TypeId == null || d.ResponsibleId == personId
                || db.Versions.Any(v => v.DocumentId == d.Id && v.UploadedById == personId) || inForce.Any(v => v.DocumentId == d.Id)
            select r;
    }

    /// <summary>Same rule as <see cref="RoleIn"/> for the document's place, plus its own shares.</summary>
    IQueryable<Reach> Reaches(Guid personId)
    {
        var places =
            from d in db.Documents
            from g in Held(personId)
            where g.SpaceId == d.SpaceId && g.DocumentId == null
                && (g.FolderId == db.Folders.Where(f => f.Id == d.FolderId).Select(f => f.AccessRootId).FirstOrDefault()
                    || g.FolderId == null && g.Role == SpaceRole.Manager)
            select new Reach { DocumentId = d.Id, Role = g.Role };
        var shares =
            from g in Held(personId)
            where g.DocumentId != null && (!g.MembersOnly || places.Any(p => p.DocumentId == g.DocumentId))
            select new Reach { DocumentId = g.DocumentId!.Value, Role = g.Role };
        return places.Concat(shares);
    }
}
