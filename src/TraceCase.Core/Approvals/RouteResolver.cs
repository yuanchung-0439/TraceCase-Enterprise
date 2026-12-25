using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;

namespace TraceCase.Core.Approvals;

public sealed record ResolvedStep(string Name, StepMode Mode, Duty? Duty, int DueDays, IReadOnlyList<Guid> People);

/// <summary>Turns a route into names. Used for the preview and for submitting, so both show the same people.</summary>
public sealed class RouteResolver(TraceDb db, OrganizationCalendar calendar)
{
    public async Task<IReadOnlyList<ResolvedStep>> Resolve(ApprovalKind kind, Document document, Level level, Guid requester, decimal? amount)
    {
        var route = await db.Routes.AsNoTracking()
            .Where(r => r.Kind == kind && (r.TypeId == null || r.TypeId == document.TypeId) && (r.Level == null || r.Level == level))
            .OrderBy(r => r.TypeId == null).ThenBy(r => r.Level == null).FirstOrDefaultAsync()
            ?? throw new Fault("no_route", "這類申請還沒有設定簽核流程，請洽文管人員。", 422);
        if (amount is null && route.Steps.Any(s => s.FromAmount is not null))
            throw new Fault("amount_required", "這個流程依金額決定關卡，請填寫金額。", 422);

        var (steps, taken) = (new List<ResolvedStep>(), new HashSet<Guid> { requester });
        foreach (var step in route.Steps.Where(s => s.Needed(level, amount)))
        {
            var people = await Find(step, document, requester, taken);
            if (people.Count == 0)
                throw new Fault("no_approver", $"「{step.Name}」這一關找不到可以簽核的人，無法送出。請洽文管人員調整流程或主管設定。", 422);
            taken.UnionWith(people);
            steps.Add(new(step.Name, step.Mode, step.Duty, step.DueDays, people));
        }
        return steps;
    }

    async Task<List<Guid>> Find(RouteStep step, Document document, Guid requester, HashSet<Guid> taken)
    {
        var today = calendar.Today;
        switch (step.Who)
        {
            case Who.Person:
                return await Free(db.People.Where(p => p.Id == step.PersonId), taken);
            case Who.Duty:
                return await Free(db.People.Where(p => (p.Duties & step.Duty!.Value) != 0), taken);
            case Who.RequesterManager:
                return await Up(await Primary(requester), taken, requester);
            default:
                var space = await db.Spaces.AsNoTracking().SingleAsync(s => s.Id == document.SpaceId);
                if (space.DepartmentId is { } department) return await Up(department, taken);
                var managers = db.Grants.Where(g => g.SpaceId == space.Id && g.FolderId == null && g.DocumentId == null && g.Role == SpaceRole.Manager
                    && (g.ExpiresAt == null || g.ExpiresAt > calendar.Now));
                return await Free(db.People.Where(p => managers.Any(g => g.Kind == PrincipalKind.Person && g.PrincipalId == p.Id
                    || g.Kind == PrincipalKind.DepartmentManagers && db.Positions.Any(x => x.PersonId == p.Id && x.IsManager && x.DepartmentId == g.PrincipalId
                        && x.From <= today && (x.To == null || x.To >= today)))), taken);
        }
    }

    public async Task<List<Guid>> ManagersOf(Guid person) => await Up(await Primary(person), [person], person);

    /// <summary>Managers of a department or the nearest one above it, without this person.</summary>
    public Task<List<Guid>> ManagersOver(Guid? department, Guid person) => Up(department, [person]);

    public Task<Guid?> Primary(Guid person)
    {
        var today = calendar.Today;
        return db.Positions.Where(p => p.PersonId == person && p.Kind == PositionKind.Primary && p.From <= today && (p.To == null || p.To >= today))
            .Select(p => (Guid?)p.DepartmentId).FirstOrDefaultAsync();
    }

    /// <summary>Managers of this department, or of the nearest one above that has somebody free. Nobody is their own manager.</summary>
    async Task<List<Guid>> Up(Guid? department, HashSet<Guid> taken, Guid? requester = null)
    {
        var today = calendar.Today;
        for (; department is { } id; department = await db.Departments.Where(d => d.Id == id).Select(d => d.ParentId).SingleAsync())
        {
            var seats = db.Positions.Where(p => p.DepartmentId == id && p.IsManager && p.From <= today && (p.To == null || p.To >= today));
            if (requester is not null && await seats.AnyAsync(p => p.PersonId == requester)) continue;
            var people = await Free(db.People.Where(p => seats.Any(s => s.PersonId == p.Id)), taken);
            if (people.Count > 0) return people;
        }
        return [];
    }

    static Task<List<Guid>> Free(IQueryable<Person> people, HashSet<Guid> taken) =>
        people.Where(p => p.Active && !taken.Contains(p.Id)).OrderBy(p => p.Name).ThenBy(p => p.Id).Select(p => p.Id).ToListAsync();
}
