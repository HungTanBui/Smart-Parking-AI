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

    [GeneratedRegex(@"\b(?:(?<half>nua nam)|(?<y>\d|mot|hai)\s+nam\b|(?<pass>ve thang|goi thang|thue bao thang))")]
    private static partial Regex YearOrPassRegex();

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
