using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Domain.ValueObjects;

public static class PlateNumber
{
    /// <summary>"51k 123.45" → "51K12345" so matching ignores how it was written.</summary>
    public static string Normalize(string? plate) =>
        new((plate ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    // VN plates: 2-digit province, 1–2 letter series (+ a digit on motorbikes), then 4–5 digits: 51K-123.45, 51G12345, 59X1 234.56, 30A-6789.
    private static readonly Regex Shape = new(@"(?<![\p{L}\d])\d{2}\s?[A-Za-z]{1,2}\d?[\s.-]{0,2}\d{3}[\s.]?\d{1,2}(?![\p{L}\d])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>The plates written in a text, in order ("đặt cho xe 51k 123.45" → "51k 123.45").</summary>
    public static IReadOnlyList<string> FindIn(string? text) =>
        string.IsNullOrEmpty(text) ? [] : Shape.Matches(text).Select(m => m.Value).ToList();

    public static bool AreEqual(string? a, string? b)
    {
        var left = Normalize(a);
        return left.Length > 0 && left == Normalize(b);
    }
}
