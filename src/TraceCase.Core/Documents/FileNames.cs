namespace TraceCase.Core.Documents;

public static class FileNames
{
    /// <summary>One spelling per name, so the same file typed on a Mac and on Windows matches.</summary>
    public static string Clean(string name)
    {
        name = name.Normalize().Trim();
        if (name.Length is 0 or > 180 || name is "." or ".." || name.Any(Refused))
            throw new Fault("bad_name", "檔名需為 1 到 180 個字，且不可含斜線、控制字元或改變文字方向的字元。", 422);
        return name;
    }

    // Direction marks can make "exe" look like "pdf".
    static bool Refused(char c) => c is '/' or '\\' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') || char.IsControl(c);

    public static void SameType(string before, string after)
    {
        if (!string.Equals(Path.GetExtension(before), Path.GetExtension(after), StringComparison.OrdinalIgnoreCase))
            throw new Fault("type_changed", $"檔案類型必須維持 {Path.GetExtension(before)}。不同類型請上傳為新文件。", 422);
    }
}
