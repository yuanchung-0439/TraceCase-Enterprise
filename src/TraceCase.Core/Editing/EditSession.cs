namespace TraceCase.Core.Editing;

public enum EditState { Open, Finishing, Held, Done }

/// <summary>Several people work on one document at once. Nobody else sees the content before it became a version.</summary>
public sealed class EditSession
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid DocumentId { get; init; }
    public required Guid BaseVersionId { get; set; }
    public EditState State { get; set; }
    /// <summary>Null until something was changed. Until then the base version is what everyone edits.</summary>
    public string? WorkingKey { get; set; }
    public string? WorkingSha256 { get; set; }
    public long WorkingSize { get; set; }
    /// <summary>Whole milliseconds, because the editor sends it back to prove that it knows the newest content.</summary>
    public required DateTimeOffset SavedAt { get; set; }
    /// <summary>The last version made from this work.</summary>
    public Guid? VersionId { get; set; }
    /// <summary>Set when the content did not become a version. Its editors have until then to correct it.</summary>
    public DateTimeOffset? HeldUntil { get; set; }
    public bool Warned { get; set; }
}

/// <summary>One open editor page. Renewing its token makes a new seat, so a save under way with the old one still counts.</summary>
public sealed class EditSeat
{
    /// <summary>Browsers slow the timers of a hidden page down to one a minute.</summary>
    public static readonly TimeSpan Present = TimeSpan.FromMinutes(2);

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SessionId { get; init; }
    public required Guid PersonId { get; init; }
    public required Guid SignInId { get; init; }
    public required byte[] TokenHash { get; init; }
    public required DateTimeOffset JoinedAt { get; init; }
    public required DateTimeOffset Until { get; init; }
    /// <summary>The page reports about every half minute.</summary>
    public required DateTimeOffset SeenAt { get; set; }
    public bool Left { get; set; }
    /// <summary>The content changed while this person was there. The editor does not say who typed what.</summary>
    public bool Changed { get; set; }
}
