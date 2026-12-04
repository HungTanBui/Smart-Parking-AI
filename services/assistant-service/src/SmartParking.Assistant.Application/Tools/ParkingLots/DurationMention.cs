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

    // "tu 6 gio chieu toi 7 gio sang hom sau", "tu 8h den 10h30": folded "tới" and "tối" are both "toi", hence the optional part of day first.
    // "từ" is optional and "g" counts as "giờ": Khôi typed "5g den 7g toi nay", "17g đến 21h", "5h-7h" (QA 02/12)
    [GeneratedRegex(@"(?:\btu\s+)?(?<=^|[^a-z\d]|\d(?:gio|h|g)(?:[0-5]?\d)?)(?<a>\d{1,2})\s*(?:gio|h|g)(?:\s*(?<am>[0-5]?\d)(?!\d|\s*(?:gio|h|g)(?![a-z])))?(?:\s+(?<ap>sang|trua|chieu|toi|dem))?(?:\s*-\s*|\s+(?:toi|d?den)\s+)(?:(?<bp>sang|trua|chieu|toi|dem)\s+)?(?<b>\d{1,2})\s*(?:gio|h|g)(?:\s*(?<bm>[0-5]?\d)(?!\d|\s*(?:gio|h|g)(?![a-z])))?(?:\s+(?<bp>sang|trua|chieu|toi|dem))?(?![a-z])"
        + @"|(?<![a-z\d])(?<a>1[0-2]|0?[1-9])(?:h(?<am>[0-5]\d))?\s*(?<ap>am|pm)(?:\s+to\s+|\s*-\s*)(?<b>1[0-2]|0?[1-9])(?:h(?<bm>[0-5]\d))?\s*(?<bp>am|pm)\b")]
    private static partial Regex ClockRangeRegex();

    // QA r4: "8:00 đến 10:00" and "19h–21h" were not read, so the user's own hours were dropped and asked again.
    // Same length as the folded text: PartOfDay maps an index of this text back to the message.
    [GeneratedRegex(@"(?<!\d)(\d{1,2}):([0-5]\d)(?!\d)")]
    private static partial Regex ColonClockRegex();

    private static string Folded(string? userMessage) =>
        ColonClockRegex().Replace(TextSearch.Fold(userMessage).Replace('–', '-').Replace('—', '-'), "$1h$2");

    // Two messages typed fast arrive as one ("từ 5g đến 7g17g đến 21h tối nay", live 02/12): the last range is the one meant
    private static Match LastRange(string folded) => ClockRangeRegex().Matches(folded) is { Count: > 0 } all ? all[^1] : Match.Empty;

    internal static bool HasClockRange(string? msg) => LastRange(Folded(msg)).Success;

    // "tối nay", "chiều mai": a part of day said apart from the hours, which then holds for a bare start ("5g đến 7g ... tối nay").
    // Read with diacritics: "tôi nay", "tới nay" and "tối hôm qua" are not it; unaccented "toi nay" is how Khôi types "tối nay"
    [GeneratedRegex(@"(?<!\p{L})(?<p>sáng|sa?ang|trưa|trua|chiều|chieu|tối|toi|đêm|dem)\s+(?:nay|mai|hôm nay|hom nay)(?!\p{L})")]
    private static partial Regex PartOfDayRegex();

    /// <summary>The part of day ("toi", "chieu"…) said apart from the hours in <paramref name="message"/>, in the clause holding
    /// <paramref name="at"/> (an index in the folded text) or anywhere when null; "" when none.</summary>
    public static string PartOfDay(string? message, int? at = null)
    {
        var text = (message ?? "").Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant();
        if (at is { } index)
        {
            // Clauses split on the same punctuation in both texts, so the clause count before the index matches
            var folded = TextSearch.Fold(text);
            var clause = folded[..Math.Min(index, folded.Length)].Count(c => ",.;!?\n".Contains(c));
            text = text.Split([',', '.', ';', '!', '?', '\n']).ElementAtOrDefault(clause) ?? "";
        }
        var part = TextSearch.Fold(PartOfDayRegex().Match(text).Groups["p"].Value);
        return part == "saang" ? "sang" : part;
    }

    // A stated start without an end: "từ 21h", "lúc 9 giờ tối", "vào 6h30 sáng", "đổi sang 8h tối" / "đổi thành 8h" (review G-d)
    [GeneratedRegex(@"\b(?:tu|luc|vao|sang|thanh)\s+(?<a>\d{1,2})\s*(?:gio|h|g)(?:\s*(?<am>[0-5]?\d)(?!\d|\s*(?:gio|h|g)(?![a-z])))?(?:\s+(?<ap>sang|trua|chieu|toi|dem))?\b")]
    private static partial Regex StartRegex();

    // A bare clock tied to a day or part of day: "8 giờ mai", "9h tối nay" (review r1, R2); a lone "2 giờ" stays a length.
    // "9g tối nay" is a clock (Khôi types "g"), but not after a network word: "sóng 4g tối nay", "bắt 4g yếu" (re-review S1)
    [GeneratedRegex(@"(?<!\b(?:mang|song|sim|goi|data|wifi|bat)\s+)\b(?<a>\d{1,2})\s*(?:gio|h|g)(?:\s*(?<am>[0-5]?\d)(?!\d|\s*(?:gio|h|g)(?![a-z])))?(?:\s+(?<ap>sang|trua|chieu|toi|dem)\b|(?=\s+(?:(?<mai>mai)|hom nay|ngay mai)\b))")]
    private static partial Regex DayClockRegex();

    // Day or part-of-day before a bare clock: "tối mai 19h", "sáng mai 8h", "thứ sáu 10h".
    [GeneratedRegex(@"\b(?:(?:sang|trua|chieu|toi|dem)\s+(?:nay|mai)|hom\s+nay|ngay\s+mai|(?:thu\s*(?:2|3|4|5|6|7|hai|ba|tu|nam|sau|bay)|chu\s*nhat|cn)(?:\s+(?:tuan\s+(?:sau|toi)|toi|nay))?)\s+(?<a>\d{1,2})\s*(?:gio|h|g)(?:\s*(?<am>[0-5]?\d)(?!\d|\s*(?:gio|h|g)(?![a-z])))?(?:\s+(?<ap>sang|trua|chieu|toi|dem)\b)?(?![a-z])")]
    private static partial Regex PrefixDayClockRegex();

    /// <summary>
    /// Start of the stay the user states (clock range or "từ/lúc/vào N giờ"), on the day they name or else the next time that
    /// clock comes round. The overnight fee depends on it: "2 tiếng từ 21h" asked at noon is 90.000đ, not the 40.000đ of noon.
    /// </summary>
    /// <param name="earlier">The start the user stated in an earlier turn, if any.</param>
    /// <param name="earlierPart">A part of day ("toi") said in an earlier turn of the same request, for a start given without one.</param>
    public static DateTimeOffset? FindStart(string? userMessage, DateTimeOffset now, DateTimeOffset? earlier = null, string? earlierPart = null)
    {
        var folded = Folded(userMessage);
        if (FromNowRegex().IsMatch(folded)) return null;
        var m = LastRange(folded) is { Success: true } range ? range
            : StartRegex().Match(folded) is { Success: true } stated ? stated
            : DayClockRegex().Match(folded) is { Success: true } dayClock ? dayClock
            : PrefixDayClockRegex().Match(folded);
        var part = m.Success ? PartOfDay(userMessage, m.Index) : "";
        var day = DayMention.Find(userMessage, now)?.Date ?? (m.Groups["mai"].Success ? DateOnly.FromDateTime(now.ToVietnam().DateTime).AddDays(1) : null);
        if (part is "" && day is null) part = earlierPart ?? "";
        if (!m.Success || (m.Groups["b"].Success ? RangeMinutes(m, part)?.From : ClockMinutes(m.Groups["a"], m.Groups["am"], m.Groups["ap"].Value is "" ? part : m.Groups["ap"].Value)) is not { } clock)
            return null;

        var vn = now.ToVietnam();
        // "từ 5g đến 7g" repeating "từ 5g den 7g toi nay" said before (QA 02/12): a bare hour under 12 is that evening hour, not 05:00 tomorrow
        if (day is null && part is "" && !m.Groups["ap"].Success && !m.Groups["bp"].Success && clock < 12 * 60
            && earlier?.ToVietnam() is { } said && (int)said.TimeOfDay.TotalMinutes == clock + 12 * 60)
            return said;
        var vnDate = DateOnly.FromDateTime(vn.DateTime);
        // Keep a future date from the earlier turn when a correction only changes the hours.
        var baseDate = day ?? (earlier?.ToVietnam() is { } prev && DateOnly.FromDateTime(prev.DateTime) > vnDate ? DateOnly.FromDateTime(prev.DateTime) : vnDate);
        var start = new DateTimeOffset(baseDate.ToDateTime(TimeOnly.MinValue).AddMinutes(clock), vn.Offset);
        return day is null && start < vn ? start.AddDays(1) : start;
    }

    // "(từ) bây giờ đến 6h sáng mai", typed without accents or spaces too: "baygio den 6h sangmai" (live test 02/12)
    [GeneratedRegex(@"\b(?:bay\s*gio|bh|gio\s+luon)\b.*?\b(?:den|toi)\s*(?<b>\d{1,2})\s*(?:gio|h|g)(?:\s*(?<bm>[0-5]?\d)(?!\d|\s*(?:gio|h|g)(?![a-z])))?(?:\s*(?<bp>sang|trua|chieu|toi|dem))?")]
    private static partial Regex FromNowRegex();

    /// <summary>
    /// A stay from now until a stated clock time: "bây giờ đến 6h sáng mai" asked at 14:00 = (now, 960 min). The end is on the day the
    /// user names, else the next time that clock comes round. Null when the message has no such phrase or the end is not after now.
    /// </summary>
    public static (DateTimeOffset Start, int Minutes)? FindFromNow(string? userMessage, DateTimeOffset now)
    {
        var m = FromNowRegex().Match(Folded(userMessage));
        if (!m.Success || ClockMinutes(m.Groups["b"], m.Groups["bm"], m.Groups["bp"].Value) is not { } clock) return null;

        var vn = now.ToVietnam();
        var day = DayMention.Find(userMessage, now)?.Date;
        var end = new DateTimeOffset((day ?? DateOnly.FromDateTime(vn.DateTime)).ToDateTime(TimeOnly.MinValue).AddMinutes(clock), vn.Offset);
        if (day is null && end <= vn) end = end.AddDays(1);
        // A couple of minutes ahead so the Backend never sees a start already in the past
        var start = new DateTimeOffset(vn.Year, vn.Month, vn.Day, vn.Hour, vn.Minute, 0, vn.Offset).AddMinutes(2);
        var minutes = (int)(end - start).TotalMinutes;
        return minutes > 0 ? (start, minutes) : null;
    }

    // "đến 10h", "tới 9 giờ tối", or (when bare) a standalone clock "9h nhé"; read with diacritics so unaccented "toi 9h" ("tối" vs "tới") is ignored.
    [GeneratedRegex(@"(?:(?<pfx>(?<!\p{L})(?:đến|den|tới)\s*)|^\s*(?:(?:à|a|ừ|u|ok|thì|thi)\s+)?)(?<b>\d{1,2})\s*(?:giờ|gio|h|g)(?:\s*(?<bm>[0-5]?\d)(?!\d))?(?:\s+(?<bp>sáng|sang|trưa|trua|chiều|chieu|tối|toi|đêm|dem))?(?!\p{L}|\d)(?(pfx)|(?:\s+(?:nhé|nhe|nha|thôi|thoi|nhá|ạ|a)){0,2}\s*[.!]?\s*$)")]
    private static partial Regex EndClockRegex();

    /// <summary>The end clock the user states alone ("à đến 10h thôi", "tới 9 giờ tối"); null when none, or when the message is a
    /// clock range / "bây giờ đến …" (Find and FindFromNow read those).</summary>
    /// <param name="start">The stay's start, so a bare end under 12 is read as the next such hour after it (start 17:00 + "đến 10h" = 22:00).</param>
    /// <param name="bare">The server just asked for the end ("gửi đến mấy giờ?"): a bare clock "9h" / "9 giờ" / "9g30" is the end too.</param>
    public static TimeOnly? FindEnd(string? userMessage, TimeOnly? start = null, bool bare = false)
    {
        var folded = Folded(userMessage);
        if (LastRange(folded).Success || FromNowRegex().IsMatch(folded)) return null;

        var lower = ColonClockRegex().Replace((userMessage ?? "").Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant(), "$1h$2");
        var m = EndClockRegex().Match(lower);
        if (!m.Success || (!bare && !m.Groups["pfx"].Success)) return null;

        var part = m.Groups["bp"].Success ? TextSearch.Fold(m.Groups["bp"].Value) : PartOfDay(userMessage);
        if (ClockMinutes(m.Groups["b"], m.Groups["bm"], part) is not { } end) return null;
        if (part is "" && start is { } s)
        {
            var from = s.Hour * 60 + s.Minute;
            if (end <= from && end < 12 * 60 && end + 12 * 60 > from) end += 12 * 60;
        }
        return TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(end % (24 * 60)));
    }

    // A lone "N giờ" only as a stay: "gửi (xe máy) 3 giờ", "trong 2 giờ", "25 giờ hết bao nhiêu" (team audit 29/10); "lúc 3 giờ chiều" stays a clock time
    [GeneratedRegex(@"(?:\b(?:gui|do|trong)(?:\s+(?!luc\b)[a-z]+){0,3}\s+(?<sh>\d{1,3})\s*gio|\b(?<eh>\d{1,3})\s*gio(?=\s+(?:thi\s+)?(?:het|tinh|bao nhieu|mat)))\b(?!\s+(?:sang|trua|chieu|toi|dem|kem|\d))")]
    private static partial Regex StayHoursRegex();

    private static int? ClockMinutes(Group hour, Group minute, string p)
    {
        var h = int.Parse(hour.Value);
        if (h > 24) return null;
        if (p is "am" or "pm") h = h % 12 + (p == "pm" ? 12 : 0);
        else if (h < 12 && (p is "chieu" or "toi" || (p == "trua" && h < 6) || (p == "dem" && h >= 6))) h += 12;
        return h % 24 * 60 + (minute.Success ? int.Parse(minute.Value) : 0);
    }

    // One part of day covers both ends when the hours run forward: "5h đến 7h tối" = 17–19, "8h tối đến 10h" = 20–22,
    // but "9h tối đến 6h" stays overnight (QA 02/12: "từ 5h đến 7h tối nay" was read as 05:00–19:00)
    private static (int From, int To)? RangeMinutes(Match m, string part)
    {
        var (ap, bp) = (m.Groups["ap"].Value, m.Groups["bp"].Value);
        if (ap is "" && bp is "") ap = part;   // the start only: "tối nay từ 9g đến 6g" still ends 06:00
        if (int.Parse(m.Groups["a"].Value) < int.Parse(m.Groups["b"].Value)) (ap, bp) = (ap is "" ? bp : ap, bp is "" ? ap : bp);
        if (ClockMinutes(m.Groups["a"], m.Groups["am"], ap) is not { } from || ClockMinutes(m.Groups["b"], m.Groups["bm"], bp) is not { } to)
            return null;
        // "11h trưa đến 2h" = 11:00–14:00, not 02:00 next day (review 02/12, C3): a bare end under 12 is the next such hour after the start
        if (bp is "" && to <= from && to < 12 * 60 && to + 12 * 60 > from) to += 12 * 60;
        return (from, to);
    }

    public static int? Find(string? userMessage)
    {
        var folded = Folded(userMessage);
        if (LastRange(folded) is { Success: true } range && RangeMinutes(range, PartOfDay(userMessage, range.Index)) is { } r)
            return r.To > r.From ? r.To - r.From : r.To - r.From + 24 * 60;   // an end before the start is on the next day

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
