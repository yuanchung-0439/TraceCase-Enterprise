using System.Text.Json;
using TraceCase.Core.Directory;
using TraceCase.Core.Signing;

namespace TraceCase.Core.Approvals;

public enum ApprovalKind { Publish, Download, LowerLevel, External, Destroy }

/// <summary>Preparing is for published files. Signing means that everyone has approved and the platform still has work: a signature, or a file to move.</summary>
public enum ApprovalState { Preparing, Open, Signing, Done, Returned, Withdrawn, Failed }

public enum StepMode { All, Any }
public enum Verdict { Approved, Returned, Transferred }

/// <summary>One request about one version. Its route and digest are fixed when it is submitted.</summary>
public sealed class Approval
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public long Number { get; private set; }
    public required ApprovalKind Kind { get; init; }
    public required Guid DocumentId { get; init; }
    public required Guid VersionId { get; init; }
    public required string Sha256 { get; init; }
    public required Guid RequesterId { get; init; }
    public required string Reason { get; init; }
    public decimal? Amount { get; init; }
    /// <summary>What exactly is asked for. Each kind has its own fields.</summary>
    public JsonDocument? Terms { get; set; }
    public ApprovalState State { get; set; }
    /// <summary>Fixed when it is submitted, so changing the document type later does not change open cases.</summary>
    public bool CompanySignature { get; set; }
    public Rendition? Rendition { get; set; }
    /// <summary>Why it failed, as a code, or what the engine says about a file that cannot become a PDF.</summary>
    public string? Problem { get; set; }
    public int CurrentStep { get; set; } = 1;
    public DateTimeOffset? DueAt { get; set; }
    /// <summary>What was already sent about the current step.</summary>
    public DateTimeOffset? RemindedAt { get; set; }
    public DateTimeOffset? EscalatedAt { get; set; }
    public DateTimeOffset? StuckAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ClosedAt { get; set; }
    public List<ApprovalStep> Steps { get; init; } = [];

    /// <summary>What people call it, such as 2026-000123.</summary>
    public string Label(OrganizationCalendar calendar) => $"{calendar.At(CreatedAt).Year}-{Number:000000}";

    /// <summary>People who sign the PDF themselves once everyone has approved.</summary>
    public List<PersonalSignature> Signatures { get; init; } = [];
    public PersonalSignature? NextSigner => Signatures.Where(s => s.SignedAt is null).MinBy(s => s.Order);
    public bool NeedsPdf => CompanySignature || Signatures.Count > 0;

    public ApprovalStep Current => Steps.Single(s => s.Order == CurrentStep);
}

public sealed class ApprovalStep
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid ApprovalId { get; init; }
    public required int Order { get; init; }
    public required string Name { get; init; }
    public required StepMode Mode { get; init; }
    public required int DueDays { get; init; }
    /// <summary>Set when the step belongs to a duty. Only people with it may take over a seat.</summary>
    public Duty? Duty { get; init; }
    /// <summary>Goes up when a later step returns the case. Earlier decisions stay on record but no longer count.</summary>
    public int Round { get; set; } = 1;
    public List<Seat> Seats { get; init; } = [];

    public IEnumerable<Seat> Active => Seats.Where(s => s.ReplacedById is null);
    public bool Approved(Seat seat) => seat.Decisions.Any(d => d.Verdict == Verdict.Approved && d.Round == Round);

    /// <summary>People who were added must always approve. Of the others, the mode decides.</summary>
    public bool Complete => Active.Where(s => s.AddedById is not null).All(Approved)
        && (Mode == StepMode.All ? Active.All(Approved) : Active.Any(s => s.AddedById is null && Approved(s)));

    /// <summary>Whether it can no longer complete with the people who are still active.</summary>
    public bool Stuck(ICollection<Guid> active) =>
        Active.Any(s => (s.AddedById is not null || Mode == StepMode.All) && !Approved(s) && !active.Contains(s.PersonId))
        || Mode == StepMode.Any && !Active.Any(s => s.AddedById is null && (Approved(s) || active.Contains(s.PersonId)));
}

/// <summary>One person's place in a step. Handing it on closes this seat and opens another.</summary>
public sealed class Seat
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid StepId { get; init; }
    public required Guid PersonId { get; init; }
    public Guid? AddedById { get; init; }
    public Guid? ReplacedById { get; set; }
    public List<Decision> Decisions { get; init; } = [];
}

/// <summary>Never changed or deleted. A database trigger enforces it.</summary>
public sealed class Decision
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SeatId { get; init; }
    public required Guid PersonId { get; init; }
    public Guid? OnBehalfOfId { get; init; }
    public required Verdict Verdict { get; init; }
    public required int Round { get; init; }
    public string? Comment { get; init; }
    public required string Sha256 { get; init; }
    public required DateTimeOffset At { get; init; }
}
