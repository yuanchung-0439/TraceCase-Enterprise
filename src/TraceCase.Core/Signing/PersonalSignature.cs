namespace TraceCase.Core.Signing;

/// <summary>The public part of a person's own card. The platform never sees the key.</summary>
public sealed class PersonCertificate
{
    public required Guid PersonId { get; init; }
    public required byte[] Raw { get; set; }
    /// <summary>SHA-256 of Raw. One card belongs to one person.</summary>
    public required string Thumbprint { get; set; }
    public required string Subject { get; set; }
    public required DateTimeOffset NotAfter { get; set; }
}

/// <summary>One person's turn to sign the approved PDF outside the platform and to send it back.</summary>
public sealed class PersonalSignature
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid ApprovalId { get; init; }
    public required int Order { get; init; }
    public required Guid PersonId { get; init; }
    /// <summary>A file that was received and is being checked. Nobody else gets it before it has passed.</summary>
    public string? CheckKey { get; set; }
    public DateTimeOffset? ReceivedAt { get; set; }
    public string? Key { get; set; }
    public string? Sha256 { get; set; }
    public long Size { get; set; }
    public string? Thumbprint { get; set; }
    /// <summary>Set only after the check. The trusted time, or when the platform received the file if there was none.</summary>
    public DateTimeOffset? SignedAt { get; set; }
    public bool TimeStamped { get; set; }
    /// <summary>Why the last file was refused, as a code.</summary>
    public string? Problem { get; set; }
}
