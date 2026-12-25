using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Notices;
using TraceCase.Core.Spaces;

namespace TraceCase.Core.Governance;

public enum HandoverKind { Left, Moved }

/// <summary>Somebody left or changed department, and documents still name them. A manager says who takes over.</summary>
public sealed class Handover
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid PersonId { get; init; }
    /// <summary>The main department before. Its manager decides.</summary>
    public Guid? DepartmentId { get; init; }
    public required HandoverKind Kind { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DoneAt { get; set; }
    public Guid? DoneById { get; set; }
    public Guid? SuccessorId { get; set; }
}

public sealed class Handovers(TraceDb db, AccessPolicy access, RouteResolver routes, Notifier notices, AuditLog audit, OrganizationCalendar calendar)
{
    /// <summary>Joins the caller's transaction, after the change to the person was stored. Nothing happens when nothing is left.</summary>
    public async Task Open(Guid person, HandoverKind kind, Guid? department)
    {
        // Leaving covers everything, so what an earlier move left open is part of it.
        if (kind == HandoverKind.Left) await db.Handovers.Where(h => h.PersonId == person && h.DoneAt == null).ExecuteDeleteAsync();
        else if (await db.Handovers.AnyAsync(h => h.PersonId == person && h.DoneAt == null && h.Kind == kind && h.DepartmentId == department)) return;
        var handover = new Handover { PersonId = person, Kind = kind, DepartmentId = department, CreatedAt = calendar.Now };
        if (!await Documents(handover).AnyAsync() && !(kind == HandoverKind.Left && await db.Comments.AnyAsync(c => c.AssigneeId == person && c.DoneAt == null && c.DeletedAt == null))) return;
        db.Handovers.Add(handover);
        foreach (var one in await Deciding(handover)) notices.Tell(one, NoticeKind.HandoverWaiting);
        await db.SaveChangesAsync();
    }

    /// <summary>The person is back where they were.</summary>
    public Task Cancel(Guid person, HandoverKind kind, Guid? department = null) =>
        db.Handovers.Where(h => h.PersonId == person && h.DoneAt == null && h.Kind == kind && (department == null || h.DepartmentId == department)).ExecuteDeleteAsync();

    /// <summary>Their own space, and those they took over from someone who is still gone.</summary>
    IQueryable<Space> Personal(Guid person) => db.Spaces.Where(s => s.OwnerId == person || s.OwnerId != null && db.People.Any(p => p.Id == s.OwnerId && !p.Active)
        && db.Grants.Any(g => g.SpaceId == s.Id && g.FolderId == null && g.DocumentId == null && g.Kind == PrincipalKind.Person && g.PrincipalId == person && g.Role == SpaceRole.Manager));

    /// <summary>What they answer for, and for someone who left also everything in their own space.</summary>
    public IQueryable<Document> Documents(Handover handover)
    {
        var (person, department) = (handover.PersonId, handover.DepartmentId);
        var documents = db.Documents.Where(d => d.DestroyedAt == null);
        return handover.Kind == HandoverKind.Left
            ? documents.Where(d => d.ResponsibleId == person || Personal(person).Any(s => s.Id == d.SpaceId))
            : documents.Where(d => d.ResponsibleId == person && db.Spaces.Any(s => s.Id == d.SpaceId && s.DepartmentId == department));
    }

    // shortcut: works out the manager of each open one, page it once hundreds are open at the same time.
    public async Task<List<Handover>> For(Guid actor)
    {
        List<Handover> mine = [];
        foreach (var handover in await db.Handovers.AsNoTracking().Where(h => h.DoneAt == null).OrderBy(h => h.Id).ToListAsync())
            if ((await Deciding(handover)).Contains(actor)) mine.Add(handover);
        return mine;
    }

    async Task<List<Guid>> Deciding(Handover handover)
    {
        var managers = await routes.ManagersOver(handover.DepartmentId, handover.PersonId);
        return managers.Count > 0 ? managers : await notices.With(Duty.Records);
    }

    public async Task Assign(Guid actor, Guid id, Guid successor)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var handover = await db.Handovers.FromSql($"select * from handovers where id = {id} and done_at is null for update").SingleOrDefaultAsync();
        if (handover is null || !(await Deciding(handover)).Contains(actor)) throw AccessPolicy.Missing();
        var left = handover.PersonId;
        if (successor == left || !await db.People.AnyAsync(p => p.Id == successor && p.Active)) throw new Fault("bad_successor", "請選擇另一位使用中的同仁接手。", 422);

        // In the space of someone who came back, their documents are theirs again.
        await db.Database.ExecuteSqlAsync($"""
            update documents d set responsible_id = s.owner_id from spaces s join people p on p.id = s.owner_id
            where s.id = d.space_id and d.responsible_id = {left} and s.owner_id <> {left} and p.active
            """);
        List<Guid> own = handover.Kind == HandoverKind.Left ? await Personal(left).Select(s => s.Id).ToListAsync() : [];
        var places = await Documents(handover).Where(d => !own.Contains(d.SpaceId)).Select(d => new { d.SpaceId, d.FolderId, Space = db.Spaces.Where(s => s.Id == d.SpaceId).Select(s => s.Name).First() }).Distinct().ToListAsync();
        var closed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var place in places)
            if (!(await access.RoleIn(successor, place.SpaceId, place.FolderId) >= SpaceRole.Editor)) closed.Add(place.Space);
        if (closed.Count > 0) throw new Fault("successor_access", $"接手人在這些空間沒有編輯權限：{string.Join("、", closed)}。請先請空間管理者開放，或改選其他人。", 422);

        var documents = await Documents(handover).Select(d => d.Id).ToListAsync();
        await db.Documents.Where(d => documents.Contains(d.Id)).ExecuteUpdateAsync(d => d.SetProperty(x => x.ResponsibleId, successor));
        foreach (var space in own)
        {
            var grant = await db.Grants.SingleOrDefaultAsync(g => g.SpaceId == space && g.FolderId == null && g.DocumentId == null && g.Kind == PrincipalKind.Person && g.PrincipalId == successor);
            if (grant is null) db.Grants.Add(grant = new() { SpaceId = space, Kind = PrincipalKind.Person, PrincipalId = successor, Role = SpaceRole.Manager });
            (grant.Role, grant.ExpiresAt) = (SpaceRole.Manager, null);
            await db.SaveChangesAsync();
        }
        // Tasks go along when the successor may read them. The others would point nowhere, so nobody holds them any more.
        var tasks = await db.Comments.Where(c => c.AssigneeId == left && c.DoneAt == null && c.DeletedAt == null && (handover.Kind == HandoverKind.Left || documents.Contains(c.DocumentId))).ToListAsync();
        var readable = await (await access.Discussable(successor)).Where(v => tasks.Select(t => t.VersionId).Contains(v.Id)).Select(v => v.Id).ToListAsync();
        foreach (var task in tasks)
            if (readable.Contains(task.VersionId)) task.AssigneeId = successor;
            else (task.AssigneeId, task.DueOn) = (null, null);

        (handover.DoneAt, handover.DoneById, handover.SuccessorId) = (calendar.Now, actor, successor);
        if (successor != actor) notices.Tell(successor, NoticeKind.HandedOver);
        audit.Append(new(actor, "person.handover", "ok", Detail: new { person = left, successor, kind = handover.Kind.ToString(), documents = documents.Count, tasks = tasks.Count, personalSpaces = own }));
        foreach (var document in await db.Documents.Where(d => documents.Contains(d.Id)).Select(d => new { d.Id, d.SpaceId }).ToListAsync())
            audit.Append(new(actor, "document.handover", "ok", document.SpaceId, document.Id, Detail: new { from = left, to = successor }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
