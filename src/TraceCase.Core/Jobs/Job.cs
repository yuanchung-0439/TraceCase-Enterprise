namespace TraceCase.Core.Jobs;

/// <summary>Finalize and Release move bytes and run here. Inspect and Preview read content and run in the Python engine.</summary>
public enum JobKind { Finalize, Inspect, Release, Preview }

public enum JobState { Waiting, Running, Done, Failed }

public sealed class Job
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required JobKind Kind { get; init; }
    public required Guid VersionId { get; init; }
    public Documents.Version Version { get; init; } = null!;
    public JobState State { get; set; }
    public int Attempt { get; set; }
    public Guid? Lease { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    /// <summary>Pauses caused by an outage. These do not count as attempts.</summary>
    public int Waits { get; set; }
    /// <summary>The policy the current worker was given.</summary>
    public int PolicyRevision { get; init; }
    public string? Error { get; set; }
}
