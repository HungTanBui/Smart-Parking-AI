using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Application.Common;

public static class TextSearch
{
    /// <summary>Strips Vietnamese diacritics + lowercases so "tan binh" matches "Tân Bình".</summary>
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var decomposed = text.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    // Longest first: "dai hoc quoc gia" must become "dhqg" before "dai hoc" turns it into "dh quoc gia".
    private static readonly (Regex Long, string Short)[] Abbreviations =
        new[] { ("ky tuc xa", "ktx"), ("dai hoc quoc gia", "dhqg"), ("dai hoc", "dh"), ("benh vien", "bv"), ("san van dong", "svd") }
            .Select(p => (new Regex($@"\b{p.Item1}\b", RegexOptions.Compiled), p.Item2)).ToArray();

    /// <summary>Writes common long forms as their usual abbreviation (input already <see cref="Fold"/>ed): "ky tuc xa" → "ktx", so both spellings match.</summary>
    public static string Abbreviate(string foldedText) =>
        Abbreviations.Aggregate(foldedText, (text, a) => a.Long.Replace(text, a.Short));

    /// <summary>
    /// Phrase search (both already <see cref="Fold"/>ed). Digits at the edges must stand alone: "quan 1" doesn't match "quan 10".
    /// <paramref name="wholeWord"/> = true also requires word boundaries ("hue" doesn't match "thue").
    /// </summary>
    public static bool ContainsTerm(string foldedText, string foldedTerm, bool wholeWord = false)
    {
        if (foldedTerm.Length == 0) return false;
        for (var i = foldedText.IndexOf(foldedTerm, StringComparison.Ordinal); i >= 0;
             i = foldedText.IndexOf(foldedTerm, i + 1, StringComparison.Ordinal))
        {
            var end = i + foldedTerm.Length;
            if (!Joined(i > 0 ? foldedText[i - 1] : null, foldedTerm[0], wholeWord)
                && !Joined(end < foldedText.Length ? foldedText[end] : null, foldedTerm[^1], wholeWord))
                return true;
        }
        return false;
    }

    private static bool Joined(char? neighbour, char edge, bool wholeWord) =>
        neighbour is { } c && (wholeWord ? char.IsLetterOrDigit(c) : char.IsDigit(c) && char.IsDigit(edge));
}
