using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Notices;

namespace TraceCase.Core.Security;

public enum CaseKind { BulkDownloads, NightDownloads, SignInGuessing, AuditChain, BackupLate }
public enum CaseState { Open, Review, Closed }
public enum CaseStep { Note, Taken, Concluded, Returned, Closed }

/// <summary>Something unusual that a person looks into. Closing it takes two people.</summary>
public sealed class SecurityCase
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public long Number { get; init; }
    public required CaseKind Kind { get; init; }
    /// <summary>The account it is about. That person never sees or handles it.</summary>
    public Guid? SubjectId { get; init; }
    public string? Detail { get; set; }
    /// <summary>How many events belong to it so far.</summary>
    public int Count { get; set; }
    public CaseState State { get; set; }
    public Guid? OwnerId { get; set; }
    public required DateTimeOffset OpenedAt { get; init; }
    public DateTimeOffset LastAt { get; set; }
    public string? Conclusion { get; set; }
    public Guid? ConcludedById { get; set; }
    public Guid? ReviewedById { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

/// <summary>Never changed, so the course of a case stays readable.</summary>
public sealed class CaseNote
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid CaseId { get; init; }
    public required Guid PersonId { get; init; }
    public required CaseStep Step { get; init; }
    public required string Text { get; init; }
    public required DateTimeOffset At { get; init; }
}

public sealed class SecurityCases(TraceDb db, Notifier notices, AuditLog audit, OrganizationCalendar calendar)
{
    public IQueryable<SecurityCase> Visible(Guid actor) => db.SecurityCases.Where(c => c.SubjectId != actor);

    /// <summary>Joins the caller's unit of work. Callers hold the alert lock, so two servers never open the same case.</summary>
    public async Task<SecurityCase> Open(CaseKind kind, Guid? subject, int count, string? detail = null)
    {
        var made = new SecurityCase { Kind = kind, SubjectId = subject, Count = count, Detail = detail, OpenedAt = calendar.Now, LastAt = calendar.Now };
        db.SecurityCases.Add(made);
        audit.Append(new(null, "case.open", "ok", Detail: new { @case = made.Id, kind = kind.ToString(), subject, count, detail }));
        var people = await notices.With(kind switch { CaseKind.AuditChain => Duty.Security | Duty.Audit, CaseKind.BackupLate => Duty.Security | Duty.PlatformAdmin, _ => Duty.Security });
        if (!people.Any(p => p != subject)) people = await notices.With(Duty.Audit);
        foreach (var person in people.Where(p => p != subject)) notices.Tell(person, NoticeKind.CaseOpened);
        return made;
    }

    public Task Take(Guid actor, Guid id) => Step(actor, id, CaseStep.Taken, "接手處理", c => c.OwnerId = actor, CaseState.Open);
    public Task Note(Guid actor, Guid id, string text) => Step(actor, id, CaseStep.Note, text, _ => { }, CaseState.Open, CaseState.Review);

    public Task Conclude(Guid actor, Guid id, string text) => Step(actor, id, CaseStep.Concluded, text, c =>
        (c.State, c.Conclusion, c.ConcludedById, c.OwnerId) = (CaseState.Review, text.Trim(), actor, c.OwnerId ?? actor), CaseState.Open);

    public Task Review(Guid actor, Guid id, bool approve, string text) => Step(actor, id, approve ? CaseStep.Closed : CaseStep.Returned, text, c =>
    {
        if (c.ConcludedById == actor) throw SecondPerson();
        if (approve) (c.State, c.ReviewedById, c.ClosedAt) = (CaseState.Closed, actor, calendar.Now);
        else (c.State, c.Conclusion, c.ConcludedById) = (CaseState.Open, null, null);
    }, CaseState.Review);

    async Task Step(Guid actor, Guid id, CaseStep step, string text, Action<SecurityCase> change, params CaseState[] from)
    {
        text = Organization.Text(text, "說明", 1000, lines: true);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"select 1 from security_cases where id = {id} for update");
        var found = await Visible(actor).SingleOrDefaultAsync(c => c.Id == id) ?? throw AccessPolicy.Missing();
        if (!from.Contains(found.State)) throw new Fault("wrong_state", "這個案件目前的狀態不能執行這個動作，請重新整理頁面。");
        change(found);
        db.CaseNotes.Add(new() { CaseId = id, PersonId = actor, Step = step, Text = text, At = calendar.Now });
        audit.Append(new(actor, "case." + step.ToString().ToLowerInvariant(), "ok", Detail: new { @case = id, text }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public static Fault SecondPerson() => new("second_person", "這一步必須由另一位資安或稽核人員處理。", 403);
}
