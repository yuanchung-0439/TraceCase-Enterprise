using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Spaces;

namespace TraceCase.Tests;

/// <summary>Finance with a sub-department, and HR. Each has a space. One person per seat.</summary>
public sealed class World
{
    public Department Finance = new() { Code = "FIN", Name = "財務部" };
    public Department Accounting = null!;
    public Department Hr = new() { Code = "HR", Name = "人資部" };
    public Space FinanceSpace = null!;
    public Space AccountingSpace = null!;
    public Space HrSpace = null!;
    /// <summary>Available, in the finance space, responsible person is "member".</summary>
    public Document Budget = null!;

    public static async Task<World> Build(TraceDb db, Func<string, Duty, Task<Person>> person)
    {
        var w = new World();
        w.Accounting = new() { Code = "ACC", Name = "會計課", ParentId = w.Finance.Id };
        (w.FinanceSpace, w.AccountingSpace, w.HrSpace) = (Of(w.Finance), Of(w.Accounting), Of(w.Hr));
        db.AddRange(w.Finance, w.Accounting, w.Hr, w.FinanceSpace, w.AccountingSpace, w.HrSpace);
        foreach (var (space, department) in new[] { (w.FinanceSpace, w.Finance), (w.AccountingSpace, w.Accounting), (w.HrSpace, w.Hr) })
            db.AddRange(
                Grant(space, PrincipalKind.Department, department.Id, SpaceRole.Editor),
                Grant(space, PrincipalKind.DepartmentManagers, department.Id, SpaceRole.Manager));
        var viewer = await person("viewer", Duty.None);
        var member = await person("member", Duty.None);
        db.AddRange(
            Seat(member.Id, w.Finance), Seat((await person("boss", Duty.None)).Id, w.Finance, manager: true),
            Seat((await person("clerk", Duty.None)).Id, w.Accounting), Seat((await person("hr", Duty.None)).Id, w.Hr),
            Seat((await person("hrboss", Duty.None)).Id, w.Hr, manager: true),
            Grant(w.FinanceSpace, PrincipalKind.Person, viewer.Id, SpaceRole.Viewer));
        await person("admin", Duty.PlatformAdmin | Duty.Security | Duty.Audit | Duty.Records);
        w.Budget = File(db, w.FinanceSpace, "預算.xlsx", member.Id);
        await db.SaveChangesAsync();
        return w;
    }

    static Space Of(Department department) => new() { Kind = SpaceKind.Department, Name = department.Name, DepartmentId = department.Id };

    public static Position Seat(Guid person, Department department, bool manager = false, DateOnly? to = null) =>
        new() { PersonId = person, DepartmentId = department.Id, IsManager = manager, From = new(2020, 1, 1), To = to };

    public static Grant Grant(Space space, PrincipalKind kind, Guid principal, SpaceRole role, Folder? folder = null, Document? document = null) =>
        new() { SpaceId = space.Id, FolderId = folder?.Id, DocumentId = document?.Id, Kind = kind, PrincipalId = principal, Role = role };

    public static Document File(TraceDb db, Space space, string name, Guid owner, Folder? folder = null, Safety safety = Safety.Available, Level level = Level.L2)
    {
        var ready = safety == Safety.Available;
        var document = new Document { SpaceId = space.Id, FolderId = folder?.Id, Name = name, ResponsibleId = owner, Level = level, CurrentVersion = ready ? 1 : null };
        db.Add(document);
        db.Add(new Core.Documents.Version { DocumentId = document.Id, Number = 1, Safety = safety, Level = level, UploadedById = owner, Size = 1 });
        return document;
    }
}
