using System.Text;
using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Speech;

/// <summary>
/// Spells numbers as Vietnamese words for voices that read digits wrong (Piper reads "15 phút" as "mười phút").
/// Plates are read character by character ("51K-123.45" → "năm một ca một hai ba bốn năm"), time "8:30" → "tám giờ ba mươi phút",
/// money "15.000đ" → "mười lăm nghìn đồng".
/// </summary>
public static partial class VietnameseNumbers
{
    private static readonly string[] Digits = ["không", "một", "hai", "ba", "bốn", "năm", "sáu", "bảy", "tám", "chín"];

    private static readonly Dictionary<char, string> Letters = new()
    {
        ['A'] = "a", ['B'] = "bê", ['C'] = "xê", ['D'] = "đê", ['E'] = "e", ['F'] = "ép", ['G'] = "giê", ['H'] = "hát",
        ['K'] = "ca", ['L'] = "lờ", ['M'] = "mờ", ['N'] = "nờ", ['P'] = "pê", ['R'] = "rờ", ['S'] = "ét", ['T'] = "tê",
        ['U'] = "u", ['V'] = "vê", ['X'] = "ích", ['Y'] = "i dài", ['Z'] = "dét"
    };

    public static string Spell(string text)
    {
        var s = Plate().Replace(text, m => SpellPlate(m.Value));
        s = Time().Replace(s, m =>
        {
            var hour = ReadInteger(long.Parse(m.Groups[1].Value));
            var minute = int.Parse(m.Groups[2].Success ? m.Groups[2].Value : "0");
            return minute == 0 ? $"{hour} giờ" : $"{hour} giờ {ReadInteger(minute)} phút";
        });
        s = Grouped().Replace(s, m => Number(m.Value.Replace(".", "")));
        s = Decimal().Replace(s, m => $"{Number(m.Groups[1].Value)} phẩy {SpellDigits(m.Groups[2].Value)}");
        s = Integer().Replace(s, m => Number(m.Value));
        s = Dong().Replace(s, " đồng");
        s = s.Replace("%", " phần trăm");
        s = SpaceBeforePunctuation().Replace(s, "$1");
        return Spaces().Replace(s, " ").Trim();
    }

    /// <summary>0 → "không", 15 → "mười lăm", 21 → "hai mươi mốt", 105 → "một trăm linh năm", 1500000 → "một triệu năm trăm nghìn".</summary>
    public static string ReadInteger(long n)
    {
        if (n == 0) return Digits[0];
        if (n < 0) return "âm " + ReadInteger(-n);

        string[] units = ["", " nghìn", " triệu", " tỷ"];
        var groups = new List<int>();
        for (var x = n; x > 0; x /= 1000) groups.Add((int)(x % 1000));
        if (groups.Count > units.Length) return SpellDigits(n.ToString());

        var parts = new List<string>();
        for (var i = groups.Count - 1; i >= 0; i--)
        {
            if (groups[i] == 0) continue;
            var leading = i == groups.Count - 1;
            parts.Add(ReadTriple(groups[i], full: !leading) + units[i]);
        }
        return string.Join(' ', parts);
    }

    private static string ReadTriple(int n, bool full)
    {
        int hundreds = n / 100, tens = n / 10 % 10, unit = n % 10;
        var sb = new StringBuilder();
        if (hundreds > 0 || full) sb.Append(Digits[hundreds]).Append(" trăm");

        if (tens == 0)
        {
            if (unit == 0) return sb.ToString();
            if (sb.Length > 0) sb.Append(" linh");
            return Append(sb, Digits[unit]);
        }

        Append(sb, tens == 1 ? "mười" : Digits[tens] + " mươi");
        return unit switch
        {
            0 => sb.ToString(),
            1 when tens >= 2 => Append(sb, "mốt"),
            4 when tens >= 2 => Append(sb, "tư"),
            5 => Append(sb, "lăm"),
            _ => Append(sb, Digits[unit])
        };
    }

    private static string Append(StringBuilder sb, string word) =>
        (sb.Length > 0 ? sb.Append(' ') : sb).Append(word).ToString();

    private static string Number(string digits) =>
        digits.Length > 12 || (digits.Length > 1 && digits[0] == '0')
            ? SpellDigits(digits)                       // codes, phone numbers: digit by digit
            : " " + ReadInteger(long.Parse(digits)) + " ";

    private static string SpellDigits(string digits) =>
        string.Join(' ', digits.Where(char.IsAsciiDigit).Select(c => Digits[c - '0']));

    private static string SpellPlate(string plate) =>
        " " + string.Join(' ', plate.ToUpperInvariant()
            .Where(char.IsAsciiLetterOrDigit)
            .Select(c => char.IsAsciiDigit(c) ? Digits[c - '0'] : Letters.GetValueOrDefault(c, c.ToString()))) + " ";

    // VN plates: 51K-123.45 · 51K12345 · 30A-999.88 · 59X1-123.45 · 51LD-1234
    [GeneratedRegex(@"\b\d{2}[A-Za-z]{1,2}\d?[-\s]?\d{3}\.?\d{1,2}\b")]
    private static partial Regex Plate();

    [GeneratedRegex(@"\b(\d{1,2})(?::|h)(\d{2})?\b(?!\.\d)")]
    private static partial Regex Time();

    [GeneratedRegex(@"\b\d{1,3}(?:\.\d{3})+(?![\d.])")]
    private static partial Regex Grouped();

    [GeneratedRegex(@"\b(\d+),(\d+)\b")]
    private static partial Regex Decimal();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Integer();

    [GeneratedRegex(@"(?<=\d|\s)đ\b|(?<=\s)(?:VNĐ|VND|vnđ)\b")]
    private static partial Regex Dong();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\s+([,.;:!?…])")]
    private static partial Regex SpaceBeforePunctuation();
}
