using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;

namespace TraceCase.Core.Directory;

public sealed record DepartmentInput(string Code, string Name, Guid? ParentId = null);
public sealed record PersonInput(string Login, string Name, string? Password = null, string? Issuer = null, string? Subject = null, Duty[]? Duties = null, string? Email = null);
public sealed record PersonChange(string? Name = null, string? Password = null, string? Issuer = null, string? Subject = null, Duty[]? Duties = null, bool? Active = null, string? Email = null);
public sealed record PositionInput(Guid DepartmentId, PositionKind Kind, DateOnly From, DateOnly? To = null, bool IsManager = false);

public sealed class Organization(TraceDb db, AuditLog audit, SignIn signIn, Governance.Handovers handovers, Notices.Notifier notices, TimeProvider clock)
{
    public static string Text(string value, string label, int limit = 100, bool lines = false)
    {
        value = value.Normalize().Trim();
        if (lines) value = value.ReplaceLineEndings("\n");
        if (value.Length == 0 || value.Length > limit || value.Any(c => char.IsControl(c) && !(lines && c == '\n')))
            throw new Fault("bad_text", $"{label}需為 1 到 {limit} 個字，且不可含控制字元。", 422);
        return value;
    }

    public static void Match(uint actual, uint expected)
    {
        if (actual != expected) throw new Fault("stale", "資料已被其他人更新，請重新整理後再修改。", 412);
    }

    /// <summary>Empty removes the address.</summary>
    static string? Address(string? email)
    {
        email = email?.Trim();
        if (string.IsNullOrEmpty(email)) return null;
        if (email.Length > 254 || email.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            throw new Fault("bad_email", "電子郵件格式不正確。", 422);
        return email;
    }

    static Duty Combine(Duty[] duties) => duties.Aggregate(Duty.None, (all, d) => all | d);

    public async Task<Department> CreateDepartment(Guid actor, DepartmentInput input)
    {
        if (input.ParentId is { } parent) await FindDepartment(parent);
        var department = new Department { Code = Code(input.Code), Name = Text(input.Name, "部門名稱"), ParentId = input.ParentId };
        db.Departments.Add(department);
        audit.Append(new(actor, "department.create", "ok", Detail: new { department.Id, department.Code, department.Name, department.ParentId }));
        await db.SaveChangesAsync();
        return department;
    }

    public async Task<Department> UpdateDepartment(Guid actor, Guid id, uint revision, DepartmentInput input)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        // Two moves checked at the same time could otherwise close a loop together.
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock({Locks.DepartmentTree})");
        var department = await FindDepartment(id);
        Match(department.Revision, revision);
        for (var at = input.ParentId; at is { } parent; at = (await FindDepartment(parent)).ParentId)
            if (parent == id) throw new Fault("department_cycle", "部門不可移到自己或下層部門之下。", 422);
        var before = new { department.Code, department.Name, department.ParentId };
        (department.Code, department.Name, department.ParentId) = (Code(input.Code), Text(input.Name, "部門名稱"), input.ParentId);
        audit.Append(new(actor, "department.update", "ok", Detail: new { id, before, after = new { department.Code, department.Name, department.ParentId } }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return department;
    }

    static string Code(string code) => Text(code, "部門代碼", 40).ToUpperInvariant();

    async Task<Department> FindDepartment(Guid id) =>
        await db.Departments.SingleOrDefaultAsync(d => d.Id == id) ?? throw new Fault("department_missing", "找不到指定的部門。", 422);

    public async Task<Person> CreatePerson(Guid? actor, PersonInput input)
    {
        var person = new Person
        {
            Login = SignIn.Normalize(Text(input.Login, "帳號", 200)),
            Name = Text(input.Name, "姓名"),
            PasswordHash = input.Password is null ? null : SignIn.HashPassword(input.Password),
            PasswordTemporary = input.Password is not null && actor is not null,
            Issuer = input.Issuer,
            Subject = input.Subject,
            Duties = Combine(input.Duties ?? []),
            Email = Address(input.Email),
            UpdatedAt = clock.GetUtcNow(),
        };
        db.People.Add(person);
        audit.Append(new(actor, "person.create", "ok", Detail: new { person.Id, person.Login, person.Name, duties = person.Duties.ToString(), person.Issuer }));
        if (person.Duties != Duty.None) await Watch(actor, person.Id);
        await db.SaveChangesAsync();
        return person;
    }

    /// <summary>Whoever manages accounts could play both people that a decision needs, so those who would notice are told.</summary>
    async Task Watch(Guid? actor, Guid person)
    {
        foreach (var one in await notices.With(Duty.Security | Duty.Audit)) if (one != actor && one != person) notices.Tell(one, Notices.NoticeKind.DutiesChanged);
    }

    public async Task<Person> UpdatePerson(Guid actor, Guid id, uint revision, PersonChange change)
    {
        if (actor == id && (change.Duties is not null || change.Active is not null)) throw SelfChange();
        await using var tx = await db.Database.BeginTransactionAsync();
        var person = await FindPerson(id, revision);
        var (before, was, duties, account) = (Describe(person), person.Active, person.Duties, (person.Issuer, person.Subject, person.Email));
        if (change.Name is not null) person.Name = Text(change.Name, "姓名");
        if (change.Email is not null) person.Email = Address(change.Email);
        if (change.Issuer is not null) person.Issuer = change.Issuer;
        if (change.Subject is not null) person.Subject = change.Subject;
        if (change.Duties is not null) person.Duties = Combine(change.Duties);
        if (change.Active is not null) person.Active = change.Active.Value;
        if (change.Password is not null)
            (person.PasswordHash, person.PasswordTemporary) = (SignIn.HashPassword(change.Password), true);
        person.UpdatedAt = clock.GetUtcNow();
        audit.Append(new(actor, "person.update", "ok", Detail: new { id, before, after = Describe(person), secretReset = change.Password is not null }));
        // A first address is no reason to worry anybody.
        var taken = actor != id && (change.Password is not null || (person.Issuer, person.Subject) != (account.Issuer, account.Subject) || account.Email is not null && person.Email != account.Email);
        if (taken) notices.Tell(id, Notices.NoticeKind.SignInChanged);
        if (person.Duties != duties || duties != Duty.None && (taken || person.Active != was)) await Watch(actor, id);
        await db.SaveChangesAsync();
        if (change.Password is not null || change.Active == false) await signIn.EndAll(id);
        if (was && !person.Active) await handovers.Open(id, Governance.HandoverKind.Left, Main(person.Positions));
        else if (!was && person.Active) await handovers.Cancel(id, Governance.HandoverKind.Left);
        await tx.CommitAsync();
        return person;
    }

    public async Task<Person> SetPositions(Guid actor, Guid id, uint revision, PositionInput[] input)
    {
        if (actor == id) throw SelfChange();
        if (input.Count(p => p.Kind == PositionKind.Primary) != 1)
            throw new Fault("primary_position", "每個人必須有一個、且只能有一個主要職務。", 422);
        if (input.Any(p => p.To < p.From))
            throw new Fault("position_dates", "職務的結束日期不可早於開始日期。", 422);
        await using var tx = await db.Database.BeginTransactionAsync();
        var person = await FindPerson(id, revision);
        foreach (var department in input.Select(p => p.DepartmentId).Distinct()) await FindDepartment(department);
        var (before, was) = (person.Positions.Select(Describe).ToList(), Main(person.Positions));
        db.Positions.RemoveRange(person.Positions);
        var next = input.Select(p => new Position
        { PersonId = id, DepartmentId = p.DepartmentId, Kind = p.Kind, IsManager = p.IsManager, From = p.From, To = p.To }).ToList();
        db.Positions.AddRange(next);
        person.UpdatedAt = clock.GetUtcNow(); // Changes the person's revision too.
        audit.Append(new(actor, "person.positions", "ok", Detail: new { id, before, after = next.Select(Describe) }));
        await db.SaveChangesAsync();
        var now = Main(next)!.Value;
        await handovers.Cancel(id, Governance.HandoverKind.Moved, now);
        if (person.Active && was is not null && was != now) await handovers.Open(id, Governance.HandoverKind.Moved, was);
        await tx.CommitAsync();
        return person;
    }

    static Guid? Main(IEnumerable<Position> positions) => positions.SingleOrDefault(p => p.Kind == PositionKind.Primary)?.DepartmentId;

    async Task<Person> FindPerson(Guid id, uint revision)
    {
        var person = await db.People.Include(p => p.Positions).SingleOrDefaultAsync(p => p.Id == id)
            ?? throw new Fault("not_found", "找不到這位人員。", 404);
        Match(person.Revision, revision);
        return person;
    }

    static object Describe(Person p) => new { p.Name, p.Active, duties = p.Duties.ToString(), p.Issuer, p.Subject, hasEmail = p.Email is not null };
    static object Describe(Position p) => new { p.DepartmentId, kind = p.Kind.ToString(), p.IsManager, p.From, p.To };
    static Fault SelfChange() => new("self_change", "不可變更自己的職責、職務或啟用狀態，請由另一位管理員處理。", 403);
}
