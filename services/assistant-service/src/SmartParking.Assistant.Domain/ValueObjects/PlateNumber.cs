using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Domain.ValueObjects;

public static class PlateNumber
{
    /// <summary>"51k 123.45" → "51K12345" so matching ignores how it was written.</summary>
    public static string Normalize(string? plate) =>
        new((plate ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static bool AreEqual(string? a, string? b)
    {
        var left = Normalize(a);
        return left.Length > 0 && left == Normalize(b);
    }
}
