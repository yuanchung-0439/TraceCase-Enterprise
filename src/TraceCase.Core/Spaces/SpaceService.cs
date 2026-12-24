using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Spaces;

public sealed record SpaceInput(SpaceKind Kind, string Name, Guid? DepartmentId = null, Guid? ManagerId = null);
public sealed record FolderInput(Guid SpaceId, string Name, Guid? ParentId = null);
public sealed record FolderChange(string Name, bool Restricted, Guid? ParentId = null);
public sealed record GrantInput(PrincipalKind Kind, Guid PrincipalId, SpaceRole Role, Guid? FolderId = null, DateTimeOffset? ExpiresAt = null);

public sealed class SpaceService(TraceDb db, AccessPolicy access, AuditLog audit, OrganizationCalendar calendar)
{
    static Fault Self() => new("self_change", "不可指派自己為空間管理者，請由另一位管理員處理。", 403);

    public async Task<Space> Create(Actor actor, SpaceInput input)
    {
        if (input.Kind == SpaceKind.Personal) throw new Fault("personal_space", "個人空間由系統自動建立。", 422);
        if (input.Kind != SpaceKind.Project && !actor.Duties.HasFlag(Duty.PlatformAdmin))
            throw new Fault("duty_required", "部門與全公司空間由平台管理員建立。你可以建立專案空間。", 403);
        var space = new Space
        {
            Kind = input.Kind,
            Name = Organization.Text(input.Name, "空間名稱"),
            DepartmentId = input.Kind == SpaceKind.Department ? input.DepartmentId ?? throw new Fault("department_missing", "請選擇部門。", 422) : null,
        };
        db.Spaces.Add(space);
        if (space.DepartmentId is { } department)
        {
            Add(space.Id, new(PrincipalKind.Department, department, SpaceRole.Editor));
            Add(space.Id, new(PrincipalKind.DepartmentManagers, department, SpaceRole.Manager));
            await Principal(PrincipalKind.Department, department);
        }
        else
        {
            var manager = input.Kind == SpaceKind.Project ? actor.Id
                : input.ManagerId ?? throw new Fault("last_manager", "請指定空間管理者。", 422);
            if (input.Kind == SpaceKind.Company && manager == actor.Id) throw Self();
            await Principal(PrincipalKind.Person, manager);
            Add(space.Id, new(PrincipalKind.Person, manager, SpaceRole.Manager));
        }
        audit.Append(new(actor.Id, "space.create", "ok", space.Id, Detail: new { kind = space.Kind.ToString(), space.Name, space.DepartmentId, input.ManagerId }));
        await db.SaveChangesAsync();
        return space;
    }

    /// <summary>Safe to call at the same time from several nodes.</summary>
    public async Task EnsurePersonal(Actor actor)
    {
        if (await db.Spaces.AnyAsync(s => s.OwnerId == actor.Id)) return;
        var (space, grant) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await db.Database.ExecuteSqlAsync($"""
            with made as (
                insert into spaces (id, kind, name, owner_id) values ({space}, {(int)SpaceKind.Personal}, {"我的空間"}, {actor.Id})
                on conflict (owner_id) do nothing returning id)
            insert into grants (id, space_id, kind, principal_id, role)
            select {grant}, id, {(int)PrincipalKind.Person}, {actor.Id}, {(int)SpaceRole.Manager} from made
            """);
    }

    public async Task<Folder> CreateFolder(Guid actor, FolderInput input)
    {
        await access.DemandSpace(actor, input.SpaceId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await Lock(input.SpaceId);
        var parent = await Parent(input.SpaceId, input.ParentId);
        await access.DemandPlace(actor, input.SpaceId, input.ParentId, SpaceRole.Editor);
        var folder = new Folder
        { SpaceId = input.SpaceId, ParentId = input.ParentId, Name = Organization.Text(input.Name, "資料夾名稱"), AccessRootId = parent?.AccessRootId };
        db.Folders.Add(folder);
        audit.Append(new(actor, "folder.create", "ok", input.SpaceId, Detail: new { folder.Id, folder.Name, folder.ParentId }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return folder;
    }

    public async Task<Folder> UpdateFolder(Guid actor, Guid id, uint revision, FolderChange change)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var spaceId = await db.Folders.Where(f => f.Id == id).Select(f => (Guid?)f.SpaceId).SingleOrDefaultAsync() ?? throw AccessPolicy.Missing();
        await Lock(spaceId);
        var folder = await db.Folders.SingleAsync(f => f.Id == id);
        var role = await access.DemandPlace(actor, spaceId, id, SpaceRole.Editor);
        Organization.Match(folder.Revision, revision);

        for (var at = change.ParentId; at is { } up; at = (await Parent(spaceId, up))!.ParentId)
            if (up == id) throw new Fault("folder_cycle", "資料夾不可移到自己或下層資料夾之內。", 422);
        var parent = await Parent(spaceId, change.ParentId);
        if (change.ParentId != folder.ParentId) await access.DemandPlace(actor, spaceId, change.ParentId, SpaceRole.Editor);
        if (change.Restricted != folder.Restricted && role < SpaceRole.Manager) throw AccessPolicy.Forbidden();
        var root = change.Restricted ? id : parent?.AccessRootId;
        if (root != folder.AccessRootId && role < SpaceRole.Manager) throw WiderAccess();

        var before = new { folder.Name, folder.ParentId, folder.Restricted };
        if (folder.Restricted && !change.Restricted) await db.Grants.Where(g => g.FolderId == id).ExecuteDeleteAsync();
        (folder.Name, folder.ParentId, folder.Restricted) = (Organization.Text(change.Name, "資料夾名稱"), change.ParentId, change.Restricted);
        audit.Append(new(actor, "folder.update", "ok", spaceId, Detail: new { id, before, after = new { folder.Name, folder.ParentId, folder.Restricted } }));
        await db.SaveChangesAsync();
        if (root != folder.AccessRootId)
        {
            // Everything below follows, down to the next folder that has its own grants.
            await db.Database.ExecuteSqlAsync($"""
                with recursive below(id) as (
                    select {id}::uuid
                    union
                    select f.id from folders f join below on f.parent_id = below.id where not f.restricted)
                update folders set access_root_id = {root} where id in (select id from below)
                """);
            await db.Entry(folder).ReloadAsync();
        }
        await tx.CommitAsync();
        return folder;
    }

    public static Fault WiderAccess() => new("wider_access", "這會改變可看到內容的人，請由空間管理者移動。", 403);

    public async Task<Grant> GrantAccess(Actor actor, Guid spaceId, GrantInput input)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var space = await Lock(spaceId);
        var appoints = input is { Kind: PrincipalKind.Person, Role: SpaceRole.Manager, FolderId: null };
        if (await access.RoleIn(actor.Id, spaceId, null) != SpaceRole.Manager)
        {
            // Lets an administrator rescue a space without a manager, but never open it for themselves.
            if (!actor.Duties.HasFlag(Duty.PlatformAdmin)) await access.DemandPlace(actor.Id, spaceId, null, SpaceRole.Manager);
            if (!appoints) throw AccessPolicy.Forbidden();
            if (input.PrincipalId == actor.Id) throw Self();
        }
        if (space.Kind == SpaceKind.Personal) throw new Fault("personal_space", "個人空間不能加入成員。請分享個別文件，或改用專案空間。", 422);
        if (input.Role == SpaceRole.Manager && (input.Kind == PrincipalKind.Department || input.FolderId is not null))
            throw new Fault("manager_principal", "空間管理者只能指派給個人或部門主管，且適用整個空間。", 422);
        if (input.FolderId is { } folderId && !await db.Folders.AnyAsync(f => f.Id == folderId && f.SpaceId == spaceId && f.Restricted))
            throw new Fault("folder_not_restricted", "請先將資料夾設為獨立授權，再加入成員。", 422);
        await Principal(input.Kind, input.PrincipalId);
        CheckExpiry(input.ExpiresAt);

        var grant = await db.Grants.SingleOrDefaultAsync(g => g.SpaceId == spaceId && g.FolderId == input.FolderId && g.DocumentId == null
            && g.Kind == input.Kind && g.PrincipalId == input.PrincipalId);
        if (grant is null) grant = Add(spaceId, input);
        else (grant.Role, grant.ExpiresAt) = (input.Role, input.ExpiresAt?.ToUniversalTime());
        audit.Append(new(actor.Id, "grant.set", "ok", spaceId, Detail: Describe(grant)));
        await db.SaveChangesAsync();
        await DemandManager(spaceId);
        await tx.CommitAsync();
        return grant;
    }

    public async Task Revoke(Actor actor, Grant grant)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await Lock(grant.SpaceId);
        await db.Entry(grant).ReloadAsync(); // Someone may have changed the role while this waited.
        if (db.Entry(grant).State == EntityState.Detached) throw AccessPolicy.Missing();
        db.Grants.Remove(grant);
        audit.Append(new(actor.Id, "grant.remove", "ok", grant.SpaceId, grant.DocumentId, Detail: Describe(grant)));
        await db.SaveChangesAsync();
        if (grant is { Role: SpaceRole.Manager }) await DemandManager(grant.SpaceId);
        await tx.CommitAsync();
    }

    public void CheckExpiry(DateTimeOffset? at)
    {
        if (at <= calendar.Now) throw new Fault("expired", "到期時間必須晚於現在。", 422);
    }

    /// <summary>
    /// Checked after a change to members, inside its transaction. Someone leaving the company must never wait
    /// for this, so an account or position can still end the last one. Administrators see those spaces listed.
    /// </summary>
    async Task DemandManager(Guid spaceId)
    {
        if (!await Managed().AnyAsync(s => s == spaceId)) throw new Fault("last_manager", "空間至少要有一位在職且沒有期限的管理者，請先指派其他人。");
    }

    /// <summary>Spaces with a manager who is active and has no end date.</summary>
    public IQueryable<Guid> Managed()
    {
        var today = calendar.Today;
        return db.Grants.Where(g => g.FolderId == null && g.DocumentId == null
            && g.Role == SpaceRole.Manager && g.ExpiresAt == null
            && (g.Kind == PrincipalKind.Person && db.People.Any(p => p.Id == g.PrincipalId && p.Active)
                || g.Kind == PrincipalKind.DepartmentManagers && db.Positions.Any(p => p.DepartmentId == g.PrincipalId && p.IsManager
                    && p.From <= today && (p.To == null || p.To >= today) && db.People.Any(x => x.Id == p.PersonId && x.Active)))).Select(g => g.SpaceId);
    }

    public async Task<string> Principal(PrincipalKind kind, Guid id) =>
        await (kind == PrincipalKind.Person
            ? db.People.Where(p => p.Id == id && p.Active).Select(p => p.Name)
            : db.Departments.Where(d => d.Id == id).Select(d => d.Name)).SingleOrDefaultAsync()
        ?? throw new Fault("principal_missing", "找不到要授權的人員或部門，或該人員已停用。", 422);

    async Task<Folder?> Parent(Guid spaceId, Guid? id) => id is null ? null
        : await db.Folders.AsNoTracking().SingleOrDefaultAsync(f => f.Id == id && f.SpaceId == spaceId)
            ?? throw new Fault("folder_missing", "找不到指定的資料夾。", 422);

    /// <summary>One change to a space's folders or members at a time.</summary>
    async Task<Space> Lock(Guid spaceId) =>
        await db.Spaces.FromSql($"select * from spaces where id = {spaceId} for update").AsNoTracking().SingleOrDefaultAsync()
            ?? throw AccessPolicy.Missing();

    Grant Add(Guid spaceId, GrantInput input)
    {
        var grant = new Grant
        {
            SpaceId = spaceId, FolderId = input.FolderId, Kind = input.Kind, PrincipalId = input.PrincipalId,
            Role = input.Role, ExpiresAt = input.ExpiresAt?.ToUniversalTime(),
        };
        db.Grants.Add(grant);
        return grant;
    }

    public static object Describe(Grant g) => new { g.Id, g.FolderId, kind = g.Kind.ToString(), g.PrincipalId, role = g.Role.ToString(), g.ExpiresAt };
}
