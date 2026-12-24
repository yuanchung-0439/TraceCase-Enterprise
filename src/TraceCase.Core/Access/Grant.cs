namespace TraceCase.Core.Access;

public enum SpaceRole { Viewer = 1, Editor = 2, Manager = 3 }

/// <summary>Department covers its sub-departments. DepartmentManagers covers only that department's managers.</summary>
public enum PrincipalKind { Person, Department, DepartmentManagers }

/// <summary>Applies to the space, or to one restricted folder, or to one shared document.</summary>
public sealed class Grant
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SpaceId { get; set; }
    public Guid? FolderId { get; init; }
    public Guid? DocumentId { get; init; }
    public required PrincipalKind Kind { get; init; }
    public required Guid PrincipalId { get; init; }
    public required SpaceRole Role { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    /// <summary>An editor's share. It works only while the person can still read the document's place.</summary>
    public bool MembersOnly { get; set; }
}
