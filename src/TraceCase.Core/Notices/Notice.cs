using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Notices;

public enum NoticeKind { YourTurn, Returned, Finished, Overdue, Stuck, Expiring, CheckOutEnded, Mentioned, Replied, Assigned, TaskDue, TaskDone, EditHeld, EditExpiring, EditGivenUp, ReviewDue, ReviewOverdue, HandoverWaiting, HandedOver, CaseOpened, PolicyProposed }

public sealed class Notice
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid PersonId { get; init; }
    public required NoticeKind Kind { get; init; }
    public Guid? ApprovalId { get; init; }
    public Guid? DocumentId { get; init; }
    public required DateTimeOffset At { get; init; }
    public DateTimeOffset? ReadAt { get; set; }
    public DateTimeOffset? MailedAt { get; set; }
    /// <summary>Set after the mail server refused the address, so it is not asked again every minute.</summary>
    public DateTimeOffset? MailAfter { get; set; }
}

/// <summary>Joins the caller's unit of work. A database trigger wakes open pages once it commits.</summary>
public sealed class Notifier(TraceDb db, TimeProvider clock)
{
    public void Tell(Guid personId, NoticeKind kind, Guid? approvalId = null, Guid? documentId = null) =>
        db.Notices.Add(new() { PersonId = personId, Kind = kind, ApprovalId = approvalId, DocumentId = documentId, At = clock.GetUtcNow() });

    public async Task<List<Guid>> With(Duty duty) => await db.People.Where(p => p.Active && (p.Duties & duty) != 0).Select(p => p.Id).ToListAsync();
}
