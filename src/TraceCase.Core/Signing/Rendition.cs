namespace TraceCase.Core.Signing;

/// <summary>The final PDF of one case: what signers saw, and later the same file with the company's signature.</summary>
public sealed class Rendition
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid ApprovalId { get; init; }
    public required Guid VersionId { get; init; }
    public required string Sha256 { get; init; }
    public required long Size { get; init; }
    public required int Pages { get; init; }
    /// <summary>Null when no earlier version was in force.</summary>
    public int? Changes { get; init; }
    /// <summary>Signatures the file already carried when it was uploaded.</summary>
    public int Signatures { get; init; }
    /// <summary>The folder in the version's zone. It names the lease, so a server that lost its job cannot write here.</summary>
    public required string Folder { get; init; }
    public string? PreparedKey { get; set; }
    public int SealBefore { get; set; }
    public int SealAfter { get; set; }
    public string? SignedKey { get; set; }
    public string? SignedSha256 { get; set; }
    public long SignedSize { get; set; }
    public string? CertificateThumbprint { get; set; }
    /// <summary>The trusted time. Set only after the independent check, so it also says that the file may be used.</summary>
    public DateTimeOffset? SignedAt { get; set; }
    /// <summary>The signed file with what proves it after the certificate has expired. Used once LongTermAt is set. The first one stays.</summary>
    public string? ExtendedKey { get; set; }
    public string? ExtendedSha256 { get; set; }
    public long ExtendedSize { get; set; }
    public DateTimeOffset? LongTermAt { get; set; }
    public DateTimeOffset? TriedAt { get; set; }

    public string Key(string name) => $"{Folder}/{name}";
}
