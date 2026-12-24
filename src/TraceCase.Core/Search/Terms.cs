using System.Text;
using System.Text.RegularExpressions;

namespace TraceCase.Core.Search;

/// <summary>How text is cut into words. The index and the query both use this, so they always agree.</summary>
public static partial class Terms
{
    // An index entry has a size limit. The full word is compared with the text afterwards.
    const int Longest = 64;

    /// <summary>
    /// One form for full-width and half-width characters. Line breaks in a PDF and the spaces that
    /// text recognition leaves between Chinese characters are not part of the sentence.
    /// </summary>
    public static string Clean(string text) => Gaps().Replace(text.Replace("\0", "").Normalize(NormalizationForm.FormKC), "");

    /// <summary>Chinese as each pair of neighbours, anything else as whole words.</summary>
    public static string[] Of(string text)
    {
        HashSet<string> terms = [];
        var word = new StringBuilder();
        Rune? before = null;
        foreach (var rune in Clean(text).ToLowerInvariant().EnumerateRunes())
        {
            var chinese = Paired(rune);
            if (chinese && before is { } first) terms.Add($"{first}{rune}");
            before = chinese ? rune : null;
            if (!chinese && Rune.IsLetterOrDigit(rune))
            {
                if (word.Length < Longest) word.Append(rune);
            }
            else Flush();
        }
        Flush();
        return [.. terms];

        void Flush()
        {
            if (word.Length > 0) terms.Add(word.ToString());
            word.Clear();
        }
    }

    /// <summary>Chinese, kana and Hangul: scripts that do not put a space between words, or join endings to them.</summary>
    static bool Paired(Rune rune) => rune.Value is 0x3005 or (>= 0x3040 and <= 0x30FF) or (>= 0x3400 and <= 0x9FFF) or (>= 0xAC00 and <= 0xD7AF)
        or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x3FFFF);

    [GeneratedRegex(@"(?<=[\u3400-\u9FFF])[ \r\n]+(?=[\u3400-\u9FFF])")]
    private static partial Regex Gaps();
}
