using System.Globalization;
using System.Text.RegularExpressions;

namespace TraceCase.Core.Documents;

public static partial class FileNames
{
    /// <summary>
    /// One spelling per name, so names that look the same are the same: accents, every kind of space
    /// and characters nobody can see.
    /// </summary>
    public static string Clean(string name)
    {
        var refused = name.Any(Refused);
        name = string.Concat(name.Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format));
        name = Extension().Replace(Spaces().Replace(name.Normalize(), " ").Trim(), "$1");
        if (refused || name.Length is 0 or > 180 || name is "." or "..")
            throw new Fault("bad_name", "檔名需為 1 到 180 個字，且不可含斜線、控制字元或改變文字方向的字元。", 422);
        return name;
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@" (\.[^. ]+)$")] private static partial Regex Extension();

    // Direction marks can make "exe" look like "pdf".
    static bool Refused(char c) => c is '/' or '\\' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') || char.IsControl(c);

    public static void SameType(string before, string after)
    {
        if (!string.Equals(Path.GetExtension(before), Path.GetExtension(after), StringComparison.OrdinalIgnoreCase))
            throw new Fault("type_changed", $"檔案類型必須維持 {Path.GetExtension(before)}。不同類型請上傳為新文件。", 422);
    }
}
