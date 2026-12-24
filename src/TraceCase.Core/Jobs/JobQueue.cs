namespace TraceCase.Core.Jobs;

public sealed class JobQueue(TraceDb db, TimeProvider clock)
{
    /// <summary>Joins the caller's unit of work, so a version never exists without its next step.</summary>
    public void Add(JobKind kind, Guid versionId) =>
        db.Jobs.Add(new() { Kind = kind, VersionId = versionId, AvailableAt = clock.GetUtcNow() });
}
