using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Duration the user states, in minutes: "1 tiếng rưỡi" = 90, "hai tiếng" = 120, "nửa tiếng" = 30, "45 phút",
/// "1 tiếng 30 phút". Eval 11/10/2026 (r100): model v3 turned "1 tiếng rưỡi" into 150 minutes.
/// "N giờ" is not read because it clashes with clock time ("lúc 3 giờ chiều"); two or more durations in a sentence → no guess.
/// </summary>
internal static partial class DurationMention
{
    private static readonly string[] NumberWords = ["", "mot", "hai", "ba", "bon", "nam", "sau", "bay", "tam", "chin", "muoi"];

    [GeneratedRegex(@"\b(?:(?<h>\d+|mot|hai|ba|bon|nam|sau|bay|tam|chin|muoi|nua)\s+tieng(?<half>\s+ruoi)?(?:\s+(?<hm>\d+)\s+phut)?|(?<m>\d+)\s+phut)\b")]
    private static partial Regex DurationRegex();

    public static int? Find(string? userMessage)
    {
        var matches = DurationRegex().Matches(TextSearch.Fold(userMessage));
        if (matches.Count != 1) return null;

        var m = matches[0];
        if (!m.Groups["h"].Success) return int.Parse(m.Groups["m"].Value);

        var h = m.Groups["h"].Value;
        var minutes = h == "nua" ? 30 : 60 * (int.TryParse(h, out var n) ? n : Array.IndexOf(NumberWords, h));
        if (m.Groups["half"].Success) minutes += 30;
        if (m.Groups["hm"].Success) minutes += int.Parse(m.Groups["hm"].Value);
        return minutes;
    }
}
