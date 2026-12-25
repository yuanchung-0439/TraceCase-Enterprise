using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Sharing;

/// <summary>Lets someone without an account download one version. The address itself is never stored, only its SHA-256.</summary>
public sealed class ExternalLink
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    /// <summary>Null for L1, which needs no approval.</summary>
    public Guid? ApprovalId { get; init; }
    public required Guid VersionId { get; init; }
    public Version Version { get; init; } = null!;
    public required Guid CreatedById { get; init; }
    /// <summary>What was agreed to. Once the file counts as more sensitive, the link stops.</summary>
    public required Level Level { get; init; }
    public required string Recipient { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required int MaxDownloads { get; init; }
    public int Downloads { get; set; }
    /// <summary>Null until the requester has fetched the address.</summary>
    public byte[]? TokenHash { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class ExternalSettings
{
    public bool Enabled { get; init; }
    public string BaseUrl { get; init; } = "";
    /// <summary>Addresses or networks, separated by commas. Only these may say where a request really comes from.</summary>
    public string TrustedProxy { get; init; } = "";
    /// <summary>Without encryption anyone on the way could read the address and take the file.</summary>
    public bool On => Enabled && BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
