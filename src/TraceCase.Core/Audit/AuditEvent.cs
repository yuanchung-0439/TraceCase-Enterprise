using System.Text.Json;

namespace TraceCase.Core.Audit;

public sealed class AuditEvent
{
    public long Id { get; init; }
    public DateTimeOffset At { get; init; }
    public string RequestId { get; init; } = "";
    public int PolicyRevision { get; init; }
    public Guid? ActorId { get; init; }
    public string Action { get; init; } = "";
    public string Result { get; init; } = "";
    public Guid? SpaceId { get; init; }
    public Guid? DocumentId { get; init; }
    public Guid? VersionId { get; init; }
    public JsonDocument? Detail { get; init; }
}

public sealed record AuditEntry(
    Guid? ActorId, string Action, string Result,
    Guid? SpaceId = null, Guid? DocumentId = null, Guid? VersionId = null, object? Detail = null);
