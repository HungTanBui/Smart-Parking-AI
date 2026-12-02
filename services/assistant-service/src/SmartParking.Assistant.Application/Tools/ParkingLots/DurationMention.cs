using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Duration the user states, in minutes: "1 tiếng rưỡi" = 90, "hai tiếng" = 120, "nửa tiếng" = 30, "45 phút",
/// "1 tiếng 30 phút", "1 tiếng 30", and a clock range "từ 6 giờ chiều tới 7 giờ sáng hôm sau" = 780.
/// Eval 11/10/2026 (r100): model v3 turned "1 tiếng rưỡi" into 150 minutes.
/// A lone "N giờ" is read only next to a stay word ("gửi 3 giờ", "25 giờ hết bao nhiêu") since it clashes with clock time ("lúc 3 giờ chiều");
/// two or more durations in a sentence → no guess.
/// </summary>
internal static partial class DurationMention
{
    private static readonly string[] NumberWords = ["", "mot", "hai", "ba", "bon", "nam", "sau", "bay", "tam", "chin", "muoi"];

    [GeneratedRegex(@"\b(?:(?<h>\d+|mot|hai|ba|bon|nam|sau|bay|tam|chin|muoi|nua)\s+tieng(?<half>\s+ruoi)?(?:\s+(?<hm>[0-5]?\d)\b(?!\s*(?:gio|h)\b)(?:\s+phut)?)?|(?<m>\d+)\s+phut)\b")]
    private static partial Regex DurationRegex();

    // "tu 6 gio chieu toi 7 gio sang hom sau", "tu 8h den 10h30": folded "tới" and "tối" are both "toi", hence the optional part of day first
    [GeneratedRegex(@"\btu\s+(?<a>\d{1,2})\s*(?:gio|h)(?:\s*(?<am>[0-5]?\d))?(?:\s+(?<ap>sang|trua|chieu|toi|dem))?\s+(?:toi|den)\s+(?<b>\d{1,2})\s*(?:gio|h)(?:\s*(?<bm>[0-5]?\d))?(?:\s+(?<bp>sang|trua|chieu|toi|dem))?\b")]
    private static partial Regex ClockRangeRegex();

    // A stated start without an end: "từ 21h", "lúc 9 giờ tối", "vào 6h30 sáng"
    [GeneratedRegex(@"\b(?:tu|luc|vao)\s+(?<a>\d{1,2})\s*(?:gio|h)(?:\s*(?<am>[0-5]?\d))?(?:\s+(?<ap>sang|trua|chieu|toi|dem))?\b")]
    private static partial Regex StartRegex();

    /// <summary>
    /// Start of the stay the user states (clock range or "từ/lúc/vào N giờ"), on the day they name or else the next time that
    /// clock comes round. The overnight fee depends on it: "2 tiếng từ 21h" asked at noon is 90.000đ, not the 40.000đ of noon.
    /// </summary>
    public static DateTimeOffset? FindStart(string? userMessage, DateTimeOffset now)
    {
        var folded = TextSearch.Fold(userMessage);
        var m = ClockRangeRegex().Match(folded) is { Success: true } range ? range : StartRegex().Match(folded);
        if (!m.Success || ClockMinutes(m.Groups["a"], m.Groups["am"], m.Groups["ap"]) is not { } clock) return null;

        var vn = now.ToVietnam();
        var day = DayMention.Find(userMessage, now)?.Date;
        var start = new DateTimeOffset((day ?? DateOnly.FromDateTime(vn.DateTime)).ToDateTime(TimeOnly.MinValue).AddMinutes(clock), vn.Offset);
        return day is null && start < vn ? start.AddDays(1) : start;
    }

    // "(từ) bây giờ đến 6h sáng mai", typed without accents or spaces too: "baygio den 6h sangmai" (live test 02/12)
    [GeneratedRegex(@"\b(?:bay\s*gio|bh|gio\s+luon)\b.*?\b(?:den|toi)\s*(?<b>\d{1,2})\s*(?:gio|h)(?:\s*(?<bm>[0-5]?\d))?(?:\s*(?<bp>sang|trua|chieu|toi|dem))?")]
    private static partial Regex FromNowRegex();

    /// <summary>
    /// A stay from now until a stated clock time: "bây giờ đến 6h sáng mai" asked at 14:00 = (now, 960 min). The end is on the day the
    /// user names, else the next time that clock comes round. Null when the message has no such phrase or the end is not after now.
    /// </summary>
    public static (DateTimeOffset Start, int Minutes)? FindFromNow(string? userMessage, DateTimeOffset now)
    {
        var m = FromNowRegex().Match(TextSearch.Fold(userMessage));
        if (!m.Success || ClockMinutes(m.Groups["b"], m.Groups["bm"], m.Groups["bp"]) is not { } clock) return null;

        var vn = now.ToVietnam();
        var day = DayMention.Find(userMessage, now)?.Date;
        var end = new DateTimeOffset((day ?? DateOnly.FromDateTime(vn.DateTime)).ToDateTime(TimeOnly.MinValue).AddMinutes(clock), vn.Offset);
        if (day is null && end <= vn) end = end.AddDays(1);
        // A couple of minutes ahead so the Backend never sees a start already in the past
        var start = new DateTimeOffset(vn.Year, vn.Month, vn.Day, vn.Hour, vn.Minute, 0, vn.Offset).AddMinutes(2);
        var minutes = (int)(end - start).TotalMinutes;
        return minutes > 0 ? (start, minutes) : null;
    }

    // A lone "N giờ" only as a stay: "gửi (xe máy) 3 giờ", "trong 2 giờ", "25 giờ hết bao nhiêu" (team audit 29/10); "lúc 3 giờ chiều" stays a clock time
    [GeneratedRegex(@"(?:\b(?:gui|do|trong)(?:\s+(?!luc\b)[a-z]+){0,3}\s+(?<sh>\d{1,3})\s*gio|\b(?<eh>\d{1,3})\s*gio(?=\s+(?:thi\s+)?(?:het|tinh|bao nhieu|mat)))\b(?!\s+(?:sang|trua|chieu|toi|dem|kem|\d))")]
    private static partial Regex StayHoursRegex();

    private static int? ClockMinutes(Group hour, Group minute, Group partOfDay)
    {
        var h = int.Parse(hour.Value);
        if (h > 24) return null;
        var p = partOfDay.Success ? partOfDay.Value : "";
        if (h < 12 && (p is "chieu" or "toi" || (p == "trua" && h < 6) || (p == "dem" && h >= 6))) h += 12;
        return h % 24 * 60 + (minute.Success ? int.Parse(minute.Value) : 0);
    }

    public static int? Find(string? userMessage)
    {
        var folded = TextSearch.Fold(userMessage);
        if (ClockRangeRegex().Match(folded) is { Success: true } range &&
            ClockMinutes(range.Groups["a"], range.Groups["am"], range.Groups["ap"]) is { } from &&
            ClockMinutes(range.Groups["b"], range.Groups["bm"], range.Groups["bp"]) is { } to)
            return to > from ? to - from : to - from + 24 * 60;   // an end before the start is on the next day

        var matches = DurationRegex().Matches(folded);
        if (matches.Count == 0 && !folded.Contains("luc ") && StayHoursRegex().Matches(folded) is [var stay])
            return 60 * int.Parse(stay.Groups["sh"].Success ? stay.Groups["sh"].Value : stay.Groups["eh"].Value);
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
