namespace TraceCase.Core.Directory;

/// <summary>Platform work, separate from any position. A duty never grants access to a document.</summary>
[Flags]
public enum Duty { None = 0, PlatformAdmin = 1, Security = 2, Audit = 4, Records = 8 }

public sealed class Person
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Login { get; init; }
    public required string Name { get; set; }
    public string? PasswordHash { get; set; }
    /// <summary>Set by an administrator, so the owner must replace it before doing anything else.</summary>
    public bool PasswordTemporary { get; set; }
    public string? Issuer { get; set; }
    public string? Subject { get; set; }
    public bool Active { get; set; } = true;
    public Duty Duties { get; set; }
    /// <summary>Set by an administrator. Notices go there when the person wants them.</summary>
    public string? Email { get; set; }
    public MailMode MailMode { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public uint Revision { get; private set; }
    public List<Position> Positions { get; init; } = [];
}

public enum MailMode { Immediate, Daily, Off }

public enum PositionKind { Primary, Concurrent, Acting }

/// <summary>Valid from the start of From to the end of To, in the organization's time zone.</summary>
public sealed class Position
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid PersonId { get; init; }
    public Guid DepartmentId { get; init; }
    public Department Department { get; init; } = null!;
    public bool IsManager { get; init; }
    public PositionKind Kind { get; init; }
    public DateOnly From { get; init; }
    public DateOnly? To { get; init; }
}

public sealed class Department
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid? ParentId { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public uint Revision { get; private set; }
}
