using System.Text.Json;
using TraceCase.Core.Jobs;

namespace TraceCase.Core.Audit;

/// <summary>Adds to the caller's unit of work, so evidence commits with the change or not at all.</summary>
public sealed class AuditLog(TraceDb db, RequestInfo request, Policy policy, TimeProvider clock)
{
    public void Append(AuditEntry e) => db.AuditEvents.Add(new AuditEvent
    {
        At = clock.GetUtcNow(),
        RequestId = request.Id,
        PolicyRevision = policy.Revision,
        ActorId = e.ActorId,
        Action = e.Action,
        Result = e.Result,
        SpaceId = e.SpaceId,
        DocumentId = e.DocumentId,
        VersionId = e.VersionId,
        Detail = e.Detail is null ? null : JsonSerializer.SerializeToDocument(e.Detail, JsonSerializerOptions.Web),
    });
}
