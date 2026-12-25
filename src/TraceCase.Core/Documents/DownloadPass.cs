namespace TraceCase.Core.Documents;

/// <summary>One approved download of one version by one person. It is spent when the first byte leaves.</summary>
public sealed class DownloadPass
{
    public required Guid ApprovalId { get; init; }
    public required Guid PersonId { get; init; }
    public required Guid VersionId { get; init; }
    public required DateTimeOffset Until { get; init; }
    public DateTimeOffset? UsedAt { get; set; }
}
