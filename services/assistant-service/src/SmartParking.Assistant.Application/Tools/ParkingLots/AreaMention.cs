using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Detects that the user names an area that EXISTS in the system ("giá rẻ nhất ở quận 1", "bãi tại Đà Nẵng").
/// Area names come from the lot data itself (Area = "TP.HCM – Quận 1 – Bến Thành"), so nothing is listed by hand.
/// Counts only when the name follows a place preposition or is an administrative unit itself ("quận …") –
/// "gần xa lộ Hà Nội" (a road in HCMC) is not mistaken for the Hà Nội area.
/// </summary>
internal static class AreaMention
{
    private static readonly string[] Prepositions = ["o", "tai", "khu vuc", "khu", "trong", "quanh", "vung"];
    private static readonly string[] AdministrativePrefixes = ["quan ", "huyen "];

    /// <param name="areas">Area of every lot in the system.</param>
    public static string? Find(string userMessage, IEnumerable<string?> areas)
    {
        var text = TextSearch.Fold(userMessage);
        return areas.OfType<string>().Distinct()
            .SelectMany(Names).Distinct()
            .Where(name => Mentions(text, TextSearch.Fold(name)))
            .OrderByDescending(name => name.Length)          // "Quận 10" beats "Quận 1" when both match
            .FirstOrDefault();
    }

    /// <summary>"TP.HCM – Thủ Đức – Thảo Điền, Thủ Thiêm (gần ĐH FPT)" → TP.HCM, Thủ Đức, Thảo Điền, Thủ Thiêm.</summary>
    private static IEnumerable<string> Names(string area) =>
        Regex.Replace(area, @"\(.*?\)", "")
            .Split(['–', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(name => name.Length >= 3);

    private static bool Mentions(string text, string name)
    {
        for (var i = text.IndexOf(name, StringComparison.Ordinal); i >= 0; i = text.IndexOf(name, i + 1, StringComparison.Ordinal))
        {
            var end = i + name.Length;
            if ((i > 0 && char.IsLetterOrDigit(text[i - 1])) || (end < text.Length && char.IsLetterOrDigit(text[end])))
                continue;   // inside another word: "hue" in "thue", "quan 1" in "quan 10"
            if (AdministrativePrefixes.Any(name.StartsWith) || AfterPreposition(text[..i]))
                return true;
        }
        return false;
    }

    private static bool AfterPreposition(string before)
    {
        var trimmed = before.TrimEnd();
        return Prepositions.Any(p => trimmed.EndsWith(p, StringComparison.Ordinal)
                                     && (trimmed.Length == p.Length || !char.IsLetterOrDigit(trimmed[^(p.Length + 1)])));
    }
}
