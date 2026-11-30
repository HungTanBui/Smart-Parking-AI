using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Months of parking the user asks about, with or without diacritics: "6 tháng", "6 thang", "sáu tháng", "nửa năm" = 6, "1 năm" = 12,
/// "vé tháng" = 1. Khôi 27/11: "tôi muốn gửi 6 tháng" was quoted as an hourly booking.
/// "tháng 12" (a calendar month) and "ngày 6 tháng 12" (a date) are not a length.
/// </summary>
internal static partial class MonthMention
{
    private static readonly string[] NumberWords = ["", "mot", "hai", "ba", "bon", "nam", "sau", "bay", "tam", "chin", "muoi"];

    [GeneratedRegex(@"(?<!\bngay\s+\d{1,2}\s+)\b(?<n>\d{1,2}|mot|hai|ba|bon|nam|sau|bay|tam|chin|muoi)\s+thang\b(?!\s*\d)")]
    private static partial Regex MonthsRegex();

    // "1 năm", "nửa năm"; not "5/2 năm nay" or "tháng 2 năm sau", which are dates (review 28/11)
    [GeneratedRegex(@"\b(?:(?<half>nua nam)|(?<![/\d]\s?)(?<!thang\s)(?<y>\d|mot|hai)\s+nam\b(?!\s*(?:nay|sau|toi|truoc|\d))|(?<pass>ve thang|goi thang|thue bao thang))")]
    private static partial Regex YearOrPassRegex();

    /// <summary>A length of months the user stated ("6 tháng", "nửa năm", "1 năm"); "vé tháng" alone is not one (review 28/11).</summary>
    public static int? FindLength(string? userMessage)
    {
        var folded = TextSearch.Fold(userMessage);
        if (MonthsRegex().IsMatch(folded)) return Find(userMessage);
        return YearOrPassRegex().Match(folded) is { Success: true } m && !m.Groups["pass"].Success ? Find(userMessage) : null;
    }

    /// <summary>Number of months, or null when the message names none.</summary>
    public static int? Find(string? userMessage)
    {
        var folded = TextSearch.Fold(userMessage);
        if (MonthsRegex().Match(folded) is { Success: true } m)
            return int.TryParse(m.Groups["n"].Value, out var n) ? n : Array.IndexOf(NumberWords, m.Groups["n"].Value);
        if (YearOrPassRegex().Match(folded) is not { Success: true } y) return null;
        if (y.Groups["half"].Success) return 6;
        if (y.Groups["y"].Success) return 12 * (int.TryParse(y.Groups["y"].Value, out var years) ? years : y.Groups["y"].Value == "mot" ? 1 : 2);
        return 1;
    }
}
