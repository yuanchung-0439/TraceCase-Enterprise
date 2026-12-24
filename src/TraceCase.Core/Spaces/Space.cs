namespace TraceCase.Core.Spaces;

public enum SpaceKind { Department, Project, Company, Personal }

public sealed class Space
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required SpaceKind Kind { get; init; }
    public required string Name { get; set; }
    public Guid? DepartmentId { get; init; }
    /// <summary>Set only for a personal space.</summary>
    public Guid? OwnerId { get; init; }
}

public sealed class Folder
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SpaceId { get; init; }
    public Guid? ParentId { get; set; }
    public required string Name { get; set; }
    /// <summary>Uses its own grants instead of the ones above it.</summary>
    public bool Restricted { get; set; }
    /// <summary>This folder or the nearest restricted one above it. Null means the space decides.</summary>
    public Guid? AccessRootId { get; set; }
    public uint Revision { get; private set; }
}
