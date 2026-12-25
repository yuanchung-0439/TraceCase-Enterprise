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

    /// <summary>Duties wait for a second person unless this is the server's own command.</summary>
    public async Task<Person> CreatePerson(Guid? actor, PersonInput input)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockAccounts();
        var duties = Combine(input.Duties ?? []);
        var waits = actor is { } one && duties != Duty.None && !await First(one);
        var person = new Person
        {
            Login = SignIn.Normalize(Text(input.Login, "帳號", 200)),
            Name = Text(input.Name, "姓名"),
            PasswordHash = input.Password is null ? null : SignIn.HashPassword(input.Password),
            PasswordTemporary = input.Password is not null && actor is not null,
            Issuer = input.Issuer,
            Subject = input.Subject,
            Duties = waits ? Duty.None : duties,
            Email = Address(input.Email),
            UpdatedAt = clock.GetUtcNow(),
        };
        db.People.Add(person);
        audit.Append(new(actor, "person.create", "ok", Detail: new { person.Id, person.Login, person.Name, duties = person.Duties.ToString(), person.Issuer }));
        if (waits) await Propose(new() { PersonId = person.Id, Grants = duties, ProposedById = actor!.Value, ProposedAt = clock.GetUtcNow() });
        else if (duties != Duty.None) await Watch(actor, person.Id);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return person;
    }

    /// <summary>Whoever manages accounts could play both people that a decision needs, so those who would notice are told.</summary>
    async Task Watch(Guid? actor, Guid person)
    {
        foreach (var one in await notices.With(Duty.Security | Duty.Audit)) if (one != actor && one != person) notices.Tell(one, Notices.NoticeKind.DutiesChanged);
    }

    /// <summary>Who may agree to a change of an account.</summary>
    public const Duty Deciders = Duty.PlatformAdmin | Duty.Security | Duty.Audit;

    /// <summary>One at a time, so that two changes together cannot get around a check that each of them passes.</summary>
    Task LockAccounts() => db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock({Locks.Accounts})");

    /// <summary>A new installation has nobody to ask. Closed accounts count, or closing the others would be a way around.</summary>
    async Task<bool> First(Guid actor) => !await db.People.AnyAsync(p => p.Id != actor && (p.Duties & Deciders) != 0);

    async Task Propose(AccountChange change)
    {
        var others = (await notices.With(Deciders)).Where(p => p != change.ProposedById && p != change.PersonId).ToList();
        if (others.Count == 0) throw new Fault("nobody_to_agree", "沒有另一位平台管理員、資安或稽核人員可以核准。請先指派另一位，或在伺服器上建立另一位平台管理員。");
        db.AccountChanges.Add(change);
        audit.Append(new(change.ProposedById, "person.propose", "ok", Detail: Describe(change)));
        foreach (var one in await notices.With(Deciders)) if (one != change.ProposedById) notices.Tell(one, Notices.NoticeKind.AccountProposed);
    }

    static void Apply(Person person, AccountChange change)
    {
        person.Duties |= change.Grants;
        if (change.PasswordHash is not null) (person.PasswordHash, person.PasswordTemporary) = (change.PasswordHash, true);
        person.Issuer = change.Issuer ?? person.Issuer;
        person.Subject = change.Subject ?? person.Subject;
    }

    public async Task<Person> UpdatePerson(Guid actor, Guid id, uint revision, PersonChange change)
    {
        if (actor == id && (change.Duties is not null || change.Active is not null)) throw SelfChange();
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockAccounts();
        var person = await FindPerson(id, revision);
        var (before, was, duties, email) = (Describe(person), person.Active, person.Duties, person.Email);
        var wanted = change.Duties is null ? duties : Combine(change.Duties);
        var asked = new AccountChange
        {
            PersonId = id,
            Grants = wanted & ~duties,
            ResetsPassword = change.Password is not null,
            PasswordHash = change.Password is null ? null : SignIn.HashPassword(change.Password),
            Issuer = change.Issuer == person.Issuer ? null : change.Issuer,
            Subject = change.Subject == person.Subject ? null : change.Subject,
            ProposedById = actor,
            ProposedAt = clock.GetUtcNow(),
        };
        var enters = actor != id && (asked.ResetsPassword || asked.Issuer is not null || asked.Subject is not null);
        if ((asked.Grants != Duty.None || enters) && await db.AccountChanges.AnyAsync(c => c.PersonId == id && c.State == AccountChangeState.Waiting))
            throw new Fault("change_waiting", "這個帳號已有一項變更等待核准，請先處理。");
        var waits = (asked.Grants != Duty.None || enters && duties != Duty.None) && !await First(actor);
        if (change.Name is not null) person.Name = Text(change.Name, "姓名");
        if (change.Email is not null) person.Email = Address(change.Email);
        if (change.Active is not null) person.Active = change.Active.Value;
        person.Duties &= wanted; // Taking away is never held up.
        if ((duties & Deciders) != 0 && (person.Duties & Deciders) == 0 && !await db.People.AnyAsync(p => p.Id != actor && p.Id != id && (p.Duties & Deciders) != 0))
            throw new Fault("last_decider", "這是最後一位能核准帳號變更的人員。請先指派另一位；需要立即停止使用時，請改為停用帳號。");
        if (waits) await Propose(asked);
        else Apply(person, asked);
        person.UpdatedAt = clock.GetUtcNow();
        audit.Append(new(actor, "person.update", "ok", Detail: new { id, before, after = Describe(person), secretReset = asked.ResetsPassword && !waits }));
        // A first address is no reason to worry anybody.
        var taken = enters && !waits || actor != id && email is not null && person.Email != email;
        if (taken) notices.Tell(id, Notices.NoticeKind.SignInChanged);
        if (person.Duties != duties || duties != Duty.None && (taken || person.Active != was)) await Watch(actor, id);
        await db.SaveChangesAsync();
        if (asked.ResetsPassword && !waits || change.Active == false) await signIn.EndAll(id);
        if (was && !person.Active) await handovers.Open(id, Governance.HandoverKind.Left, Main(person.Positions));
        else if (!was && person.Active) await handovers.Cancel(id, Governance.HandoverKind.Left);
        await tx.CommitAsync();
        return person;
    }

    /// <summary>Anyone who may decide can refuse, also the owner of the account and whoever asked. Agreeing takes somebody else.</summary>
    public async Task DecideAccount(Guid actor, Guid id, bool approve, string note)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockAccounts();
        var change = await db.AccountChanges.Include(c => c.Person).SingleOrDefaultAsync(c => c.Id == id && c.State == AccountChangeState.Waiting)
            ?? throw new Fault("wrong_state", "這項帳號變更已經處理完成，請重新整理頁面。");
        if (approve)
        {
            if (actor == change.ProposedById || actor == change.PersonId) throw new Fault("second_person", "必須由提出人和當事人以外的平台管理員、資安或稽核人員核准。", 403);
            if (!change.Person.Active) throw new Fault("account_closed", "這個帳號已停用，不能核准變更。");
            Apply(change.Person, change);
            change.Person.UpdatedAt = clock.GetUtcNow();
            if (change.ResetsPassword || change.Issuer is not null || change.Subject is not null) notices.Tell(change.PersonId, Notices.NoticeKind.SignInChanged);
            await Watch(actor, change.PersonId);
        }
        (change.State, change.DecidedById, change.DecidedAt) = (approve ? AccountChangeState.Approved : AccountChangeState.Refused, actor, clock.GetUtcNow());
        (change.Note, change.PasswordHash) = (Text(note, "說明", 500, lines: true), null);
        audit.Append(new(actor, "person.decide", approve ? "ok" : "rejected", Detail: new { change = Describe(change), change.Note }));
        await db.SaveChangesAsync();
        if (approve && change.ResetsPassword) await signIn.EndAll(change.PersonId);
        await tx.CommitAsync();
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
    static object Describe(AccountChange c) => new { id = c.PersonId, grants = c.Grants.ToString(), secretReset = c.ResetsPassword, c.Issuer, c.Subject };
    static object Describe(Position p) => new { p.DepartmentId, kind = p.Kind.ToString(), p.IsManager, p.From, p.To };
    static Fault SelfChange() => new("self_change", "不可變更自己的職責、職務或啟用狀態，請由另一位管理員處理。", 403);
}
