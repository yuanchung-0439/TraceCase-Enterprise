namespace TraceCase.Core.Jobs;

/// <summary>Finalize, Release, Relocate and Destroy move bytes, Sign uses the key and Stamp the network, so they run here. The others read content and run in the Python engine.</summary>
public enum JobKind { Finalize, Inspect, Release, Preview, Render, Seal, Sign, Verify, Relocate, Destroy, VerifyPersonal, Extend, Stamp }

public enum JobState { Waiting, Running, Done, Failed }

public sealed class Job
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required JobKind Kind { get; init; }
    public required Guid VersionId { get; init; }
    public Documents.Version Version { get; init; } = null!;
    /// <summary>Set for the steps of a case. Their outcome moves the case and never the file's safety.</summary>
    public Guid? ApprovalId { get; init; }
    public JobState State { get; set; }
    public int Attempt { get; set; }
    public Guid? Lease { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    /// <summary>One of very many. It waits while anybody waits for something of their own.</summary>
    public bool Bulk { get; init; }
    /// <summary>Pauses caused by an outage. These do not count as attempts.</summary>
    public int Waits { get; set; }
    /// <summary>The policy the current worker was given.</summary>
    public int PolicyRevision { get; init; }
    public string? Error { get; set; }
}
