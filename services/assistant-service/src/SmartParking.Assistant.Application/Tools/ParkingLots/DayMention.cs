using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Day the user names in words: "thứ hai tới", "thứ 7 tuần sau", "chủ nhật này", "sáng mai", "ngày kia", "tối nay".
/// Eval 16/10/2026: model v6 turned "8 giờ sáng thứ hai tới" (asked on a Friday) into the next day, a Saturday.
/// A numeric date after "ngày" or with a year ("ngày 05/12", "05/12/2026") is that day; no guess (null) for "ngày 20" alone, an invalid date, or two different days.
/// Bare "mai"/"mốt" are not read: "mai" is also a name (đường Mai Chí Thọ) and "mot" is also "một".
/// </summary>
internal static partial class DayMention
{
    /// <param name="TodayIfNotPast">A bare "thứ X" said on day X: today if the time hasn't passed yet, else next week.</param>
    public sealed record Day(DateOnly Date, bool TodayIfNotPast = false);

    [GeneratedRegex(@"\b(?:(?<vehicle>xe\s+)?thu\s*(?<w>2|3|4|5|6|7|hai|bay|ba|tu|nam|sau)|(?<cn>chu\s*nhat|cn))\b(?:\s+(?<q>tuan\s+(?:sau|toi)|toi|nay))?")]
    private static partial Regex WeekdayRegex();

    [GeneratedRegex(@"\b(?:(?<today>hom\s+nay|(?:sang|trua|chieu|toi|dem)\s+nay)|(?<tomorrow>ngay\s*mai|(?:sa?ang|trua|chieu|toi|dem)\s*mai|mai\s+(?:sang|trua|chieu|toi|dem|luc|(?=\d))|tomorrow(?=\s+\d{1,2}(?::[0-5]\d)?\s*(?:am|pm)\b))|(?<after>ngay\s+kia|ngay\s+mot))\b")]
    private static partial Regex RelativeRegex();

    [GeneratedRegex(@"\b\d{1,2}\s*/\s*\d{1,2}\b|\bngay\s+\d{1,2}\b")]
    private static partial Regex NumericDateRegex();

    public static bool HasNumericDate(string? userMessage) => NumericDateRegex().IsMatch(TextSearch.Fold(userMessage));

    // Folding turns "tối" (evening) and "tới" (coming) both into "toi": "thứ sáu tối" is checked on the text with diacritics.
    [GeneratedRegex(@"\b(?:(?<vehicle>xe\s+)?thứ\s*\w+|chủ\s*nhật|cn)\s+tối", RegexOptions.IgnoreCase)]
    private static partial Regex WeekdayEveningRegex();

    private static readonly string[] WeekdayWords = ["", "", "hai", "ba", "tu", "nam", "sau", "bay"];

    public static Day? Find(string? userMessage, DateTimeOffset now)
    {
        var text = TextSearch.Fold(userMessage);
        var today = DateOnly.FromDateTime(now.ToVietnam().DateTime);
        if (NumericDateRegex().IsMatch(text) && Numeric(text, today) is null) return null;

        var evening = WeekdayEveningRegex().Matches((userMessage ?? "").Normalize()).Any(m => !m.Groups["vehicle"].Success);
        var days = new List<Day>();
        foreach (Match m in WeekdayRegex().Matches(text))
            if (!m.Groups["vehicle"].Success) days.Add(Weekday(m, today, evening));
        foreach (Match m in RelativeRegex().Matches(text))
            days.Add(new(today.AddDays(m.Groups["today"].Success ? 0 : m.Groups["tomorrow"].Success ? 1 : 2)));

        if (NumericDateRegex().IsMatch(text)) days.Insert(0, Numeric(text, today)!);   // "thứ hai 20/10" on a Tuesday: two days, no guess
        return days.Select(d => d.Date).Distinct().Count() == 1 ? days[0] : null;
    }

    // Only after "ngày" or with a year: "24/7" (lot names), "12/3 Lê Lợi" (addresses) are not dates (review)
    [GeneratedRegex(@"\bngay\s+(?<d>\d{1,2})\s*/\s*(?<m>\d{1,2})(?:\s*/\s*(?<y>\d{4}))?(?![\d/])|(?<!\d)(?<d>\d{1,2})\s*/\s*(?<m>\d{1,2})\s*/\s*(?<y>\d{4})(?![\d/])")]
    private static partial Regex FullDateRegex();

    // D-RC-02 (live 03/12): "ngày 05/12/2026 11h" drafted 04/12 – the time was read, the date left out. One valid dd/mm(/yyyy) is that
    // day (a day just past is asked back, one months past without a year is next year's); "24/24" (a lot name), a bare "ngày 20" or two dates stay unread.
    private static Day? Numeric(string text, DateOnly today)
    {
        var found = FullDateRegex().Matches(text)
            .Select(m => (d: int.Parse(m.Groups["d"].Value), mo: int.Parse(m.Groups["m"].Value), y: m.Groups["y"].Success ? int.Parse(m.Groups["y"].Value) : (int?)null))
            .Where(x => x.mo is >= 1 and <= 12 && x.d >= 1 && x.d <= DateTime.DaysInMonth(x.y ?? today.Year, x.mo))
            // a day just past stays past (BookingQuestion asks START_IN_PAST); "05/01" typed in December is next year's
            .Select(x => new DateOnly(x.y ?? today.Year, x.mo, x.d) is var date && x.y is null && date.AddDays(60) < today ? date.AddYears(1) : date)
            .Distinct().ToList();
        return found is [var only] ? new Day(only) : null;
    }

    private static Day Weekday(Match m, DateOnly today, bool evening)
    {
        var target = m.Groups["cn"].Success ? DayOfWeek.Sunday : Number(m.Groups["w"].Value) switch
        {
            2 => DayOfWeek.Monday, 3 => DayOfWeek.Tuesday, 4 => DayOfWeek.Wednesday,
            5 => DayOfWeek.Thursday, 6 => DayOfWeek.Friday, _ => DayOfWeek.Saturday
        };
        // Weeks start on Monday: Monday = 0 … Sunday = 6.
        int Index(DayOfWeek d) => ((int)d + 6) % 7;
        var ahead = (Index(target) - Index(today.DayOfWeek) + 7) % 7;
        var qualifier = m.Groups["q"].Value;

        if (qualifier.StartsWith("tuan"))   // "thứ X tuần sau": day X of next week
            return new(today.AddDays(7 - Index(today.DayOfWeek) + Index(target)));
        if (qualifier == "toi" && !evening) // "thứ X tới": the coming one, never today
            return new(today.AddDays(ahead == 0 ? 7 : ahead));
        return new(today.AddDays(ahead), TodayIfNotPast: ahead == 0);   // bare "thứ X" / "thứ X này"
    }

    private static int Number(string word) => int.TryParse(word, out var n) ? n : Array.IndexOf(WeekdayWords, word);
}
