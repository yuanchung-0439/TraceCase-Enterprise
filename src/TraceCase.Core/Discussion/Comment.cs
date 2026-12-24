using TraceCase.Core.Documents;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Discussion;

/// <summary>Something said about one version, as plain text. With an assignee it is a task.</summary>
public sealed class Comment
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid DocumentId { get; init; }
    public Document Document { get; init; } = null!;
    public required Guid VersionId { get; init; }
    public Version Version { get; init; } = null!;
    /// <summary>Set for replies, which have none of their own.</summary>
    public Guid? ParentId { get; init; }
    public required Guid AuthorId { get; init; }
    /// <summary>Emptied when deleted.</summary>
    public required string Body { get; set; }
    public Guid[] Mentions { get; set; } = [];
    public Guid? AssigneeId { get; set; }
    public DateOnly? DueOn { get; set; }
    public DateTimeOffset? RemindedAt { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    public Guid? DoneById { get; set; }
    public required DateTimeOffset At { get; init; }
    public DateTimeOffset? EditedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
