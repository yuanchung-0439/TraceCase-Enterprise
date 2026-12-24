namespace TraceCase.Core;

public static class Like
{
    /// <summary>A pattern that treats the user's % and _ as ordinary characters.</summary>
    public static string Contains(string text) =>
        "%" + text.Normalize().Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
}
