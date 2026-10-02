using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Application.Speech;

/// <summary>Chuẩn hoá câu trả lời (có thể chứa markdown/emoji/link) thành văn bản để đọc thành tiếng.</summary>
public static partial class SpeechText
{
    public static string Prepare(string text, int maxChars)
    {
        var s = Url().Replace(text, " ");
        s = MarkdownLink().Replace(s, "$1");                 // [nhãn](link) → nhãn
        s = BulletOrNumber().Replace(s, "");                 // "- ", "* ", "1. " đầu dòng
        s = s.Replace("**", "").Replace("__", "");

        // Mỗi dòng là một ý: thêm dấu chấm nếu dòng chưa có dấu kết thúc để giọng đọc ngắt nghỉ.
        var lines = s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Length > 0 && ".!?:;,".Contains(l[^1]) ? l : l + ".");
        s = string.Join(' ', lines);

        var sb = new StringBuilder(s.Length);
        foreach (var rune in s.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.OtherSymbol or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse) continue; // emoji
            if (rune.Value is '*' or '#' or '`' or '>' or '|' or '_' or '~') continue;
            sb.Append(rune.ToString());
        }

        s = Whitespace().Replace(sb.ToString(), " ").Trim();
        return Truncate(s, maxChars);
    }

    private static string Truncate(string s, int maxChars)
    {
        if (s.Length <= maxChars) return s;
        var cut = s[..maxChars];
        var end = cut.LastIndexOfAny(['.', '!', '?']);
        return end > maxChars / 2 ? cut[..(end + 1)] : cut.TrimEnd() + "…";
    }

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex Url();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"(?m)^\s*([-*•]|\d+[.)])\s+")]
    private static partial Regex BulletOrNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
