using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Audit;

namespace TraceCase.Core.Directory;

public sealed class SignIn(TraceDb db, AuditLog audit, TimeProvider clock)
{
    public static readonly TimeSpan Longest = TimeSpan.FromHours(8), Idle = TimeSpan.FromMinutes(30);
    public const int Attempts = 5;
    static readonly PasswordHasher<Person> Hasher = new();
    static readonly string Decoy = Hasher.HashPassword(null!, Guid.NewGuid().ToString());
    static readonly Fault Wrong = new("bad_credentials", "帳號或密碼不正確。", 401);

    public static string Normalize(string login) => login.Trim().Normalize().ToLowerInvariant();

    public static string HashPassword(string password)
    {
        if (password.Length is < 12 or > 256)
            throw new Fault("weak_password", "密碼需為 12 到 256 個字元。", 422);
        return Hasher.HashPassword(null!, password);
    }

    static bool Matches(Person? person, string password) =>
        password.Length <= 256
        // The decoy keeps the response time equal for accounts that do not exist.
        & Hasher.VerifyHashedPassword(null!, person?.PasswordHash ?? Decoy, password.Length <= 256 ? password : "")
            != PasswordVerificationResult.Failed
        & person is { Active: true, PasswordHash: not null };

    public async Task<Session> Password(string login, string password)
    {
        login = Normalize(login);
        if (login.Length is 0 or > 200) throw Wrong;
        await Count(login);
        var person = await db.People.SingleOrDefaultAsync(p => p.Login == login);
        if (!Matches(person, password))
        {
            audit.Append(new(person?.Id, "session.start", "refused"));
            await db.SaveChangesAsync();
            throw Wrong;
        }
        await db.SignInAttempts.Where(a => a.Login == login).ExecuteDeleteAsync();
        return await Start(person!, "password");
    }

    async Task Count(string login)
    {
        var now = clock.GetUtcNow();
        var until = now.AddMinutes(15);
        // Counts before checking the password, so parallel guesses cannot pass the limit.
        var count = (await db.Database.SqlQuery<int>($"""
            insert into sign_in_attempts as a (login, count, until) values ({login}, 1, {until})
            on conflict (login) do update set
                count = case when a.until <= {now} then 1 else least(a.count + 1, {Attempts + 1}) end,
                until = case when a.until > {now} and a.count >= {Attempts} then a.until else {until} end
            returning count as "Value"
            """).ToListAsync()).Single();
        if (count > Attempts)
            throw new Fault("account_locked", "密碼錯誤次數過多，請 15 分鐘後再試，或洽平台管理員。", 429);
    }

    /// <summary>Asked again before approving. Guesses count together with those at the sign-in page.</summary>
    public async Task Confirm(Actor actor, string password)
    {
        var person = await db.People.AsNoTracking().SingleAsync(p => p.Id == actor.Id);
        await Count(person.Login);
        if (!Matches(person, password))
        {
            audit.Append(new(actor.Id, "session.confirm", "refused"));
            await db.SaveChangesAsync();
            throw new Fault("bad_credentials", "密碼不正確，請再試一次。", 403);
        }
        await db.SignInAttempts.Where(a => a.Login == person.Login).ExecuteDeleteAsync();
        await Confirmed(actor.SessionId, actor.Id, "password");
    }

    /// <summary>The provider must name the same person and say that they signed in just now.</summary>
    public async Task ConfirmExternal(Guid sessionId, string issuer, string subject, DateTimeOffset? signedInAt)
    {
        var now = clock.GetUtcNow();
        var person = await db.Sessions.Where(s => s.Id == sessionId && s.Person.Active && s.Person.Issuer == issuer && s.Person.Subject == subject)
            .Select(s => (Guid?)s.PersonId).SingleOrDefaultAsync();
        // Two minutes also allows for clocks that differ a little.
        if (person is null || !((now - signedInAt)?.Duration() <= TimeSpan.FromMinutes(2)))
            throw new Fault("confirm_failed", "再次驗證沒有成功，請用原本的帳號重新登入。", 403);
        await Confirmed(sessionId, person.Value, "external");
    }

    async Task Confirmed(Guid sessionId, Guid personId, string method)
    {
        audit.Append(new(personId, "session.confirm", "ok", Detail: new { method }));
        await db.SaveChangesAsync();
        await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmedAt, clock.GetUtcNow()));
    }

    /// <summary>The identity provider proves who someone is. Only an administrator decides who may enter.</summary>
    public async Task<Session> External(string issuer, string subject) =>
        await Start(await db.People.SingleOrDefaultAsync(p => p.Issuer == issuer && p.Subject == subject && p.Active)
            ?? throw new Fault("not_registered", "此帳號尚未在平台登記，請洽平台管理員。", 403), "external");

    async Task<Session> Start(Person person, string method)
    {
        var now = clock.GetUtcNow();
        var session = new Session { PersonId = person.Id, CreatedAt = now, SeenAt = now };
        db.Sessions.Add(session);
        audit.Append(new(person.Id, "session.start", "ok", Detail: new { method }));
        await db.SaveChangesAsync();
        return session;
    }

    /// <summary>Null when the session ended, expired, or its person was disabled. An open page that only listens is not activity.</summary>
    public async Task<Actor?> Resume(Guid sessionId, bool active = true)
    {
        var now = clock.GetUtcNow();
        var found = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.Person.Active && s.CreatedAt > now - Longest && s.SeenAt > now - Idle)
            .Select(s => new { s.SeenAt, s.Person.Id, s.Person.Name, s.Person.Duties, s.Person.PasswordTemporary, s.ConfirmedAt })
            .SingleOrDefaultAsync();
        if (found is null) return null;
        if (active && now - found.SeenAt > TimeSpan.FromMinutes(1))
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.SeenAt, now));
        return new(found.Id, sessionId, found.Name, found.Duties, found.PasswordTemporary, found.ConfirmedAt);
    }

    public async Task End(Actor actor)
    {
        audit.Append(new(actor.Id, "session.end", "ok"));
        await db.SaveChangesAsync();
        await db.Sessions.Where(s => s.Id == actor.SessionId).ExecuteDeleteAsync();
    }

    public Task EndAll(Guid personId, Guid? except = null) =>
        db.Sessions.Where(s => s.PersonId == personId && s.Id != except).ExecuteDeleteAsync();

    public async Task ChangePassword(Actor actor, string current, string next)
    {
        var hash = HashPassword(next);
        var person = await db.People.SingleAsync(p => p.Id == actor.Id);
        if (!Matches(person, current)) throw new Fault("bad_credentials", "目前的密碼不正確。", 403);
        await using var tx = await db.Database.BeginTransactionAsync();
        person.PasswordHash = hash;
        person.PasswordTemporary = false;
        audit.Append(new(actor.Id, "person.secret", "ok"));
        await db.SaveChangesAsync();
        await EndAll(actor.Id, actor.SessionId);
        await tx.CommitAsync();
    }
}
