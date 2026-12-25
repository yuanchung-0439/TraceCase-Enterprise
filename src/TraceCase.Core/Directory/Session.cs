namespace TraceCase.Core.Directory;

/// <summary>Kept in the database so every API node sees a sign-out at once.</summary>
public sealed class Session
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid PersonId { get; init; }
    public Person Person { get; init; } = null!;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset SeenAt { get; set; }
    /// <summary>When this person last proved who they are again, which approving needs.</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }
}

/// <summary>Counted by the name typed, not by person, so unknown accounts lock the same way.</summary>
public sealed class SignInAttempt
{
    public required string Login { get; init; }
    public int Count { get; init; }
    public DateTimeOffset Until { get; init; }
}

/// <summary>Who is making the current request.</summary>
public sealed record Actor(Guid Id, Guid SessionId, string Name, Duty Duties, bool PasswordTemporary, DateTimeOffset? Confirmed = null);
