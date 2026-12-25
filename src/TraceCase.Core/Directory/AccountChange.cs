namespace TraceCase.Core.Directory;

public enum AccountChangeState { Waiting, Approved, Refused }

/// <summary>More authority for an account, or another way into one that has some. Counts once a second person agrees.</summary>
public sealed class AccountChange
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid PersonId { get; init; }
    public Person Person { get; init; } = null!;
    public Duty Grants { get; init; }
    public bool ResetsPassword { get; init; }
    /// <summary>Kept only while the change waits.</summary>
    public string? PasswordHash { get; set; }
    public string? Issuer { get; init; }
    public string? Subject { get; init; }
    public AccountChangeState State { get; set; }
    public required Guid ProposedById { get; init; }
    public required DateTimeOffset ProposedAt { get; init; }
    public Guid? DecidedById { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Note { get; set; }
}
