namespace TraceCase.Core;

/// <summary>PostgreSQL advisory lock numbers, listed together so none is used twice.</summary>
public static class Locks
{
    public const long DepartmentTree = 1;
    public const long CleanUp = 2;
    public const long Alerts = 3;
    public const long LevelPolicy = 4;
}
