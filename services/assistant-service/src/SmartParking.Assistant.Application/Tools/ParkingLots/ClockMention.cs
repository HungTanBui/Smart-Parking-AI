using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Start clock time the user states, with or without diacritics: "3 giờ chiều" = 15:00, "15h", "7h tối", "8h30", "8 giờ rưỡi",
/// "3 gio chieu". Plan 27/11: the model kept its own guessed time of day; this lets the server take the user's.
/// "N giờ" as a stay ("gửi 3 giờ") and the end of a range ("đến 11h") are not starts. 1–11 without sáng/chiều, or a bare "toi"
/// that may be "tới" (coming) rather than "tối" (evening), is <see cref="Clock.Ambiguous"/> – the caller asks back (Khôi chose 27/11).
/// </summary>
internal static partial class ClockMention
{
    /// <param name="Minutes">Minutes after midnight; for an ambiguous time, the morning reading.</param>
    public sealed record Clock(int Minutes, bool Ambiguous);

    [GeneratedRegex(@"\b(?<a>\d{1,2})\s*(?:gio|h)(?:\s*(?<am>[0-5]\d)\b|\s+(?<half>ruoi)\b)?(?:\s+(?<ap>sang|trua|chieu|toi|dem)\b(?<nay>\s+nay)?)?(?!\s*(?:/|tieng|phut))")]
    private static partial Regex ClockRegex();

    // "gửi 3 giờ", "trong 2h", "thêm 2 giờ": a stay, not a clock. "đến 11h", "tới 11h": the end of a range.
    [GeneratedRegex(@"\b(?:gui|trong|them|den|toi|ra)\s*$")]
    private static partial Regex NotStartPrefixRegex();

    [GeneratedRegex(@"\d\s*(?:giờ|gio|h)\S*\s+tới", RegexOptions.IgnoreCase)]
    private static partial Regex ComingRegex();

    [GeneratedRegex(@"\d\s*(?:giờ|gio|h)\S*\s+tối", RegexOptions.IgnoreCase)]
    private static partial Regex EveningRegex();

    /// <summary>The single start time in the message; null when none, or when two different ones are named.</summary>
    public static Clock? Find(string? userMessage)
    {
        var folded = TextSearch.Fold(userMessage);
        var original = (userMessage ?? "").Normalize();
        var starts = new List<Match>();
        Match? end = null;
        foreach (Match m in ClockRegex().Matches(folded))
            if (NotStartPrefixRegex().IsMatch(folded[..m.Index])) end ??= m;
            else starts.Add(m);

        var found = starts.Select(m => Read(m, original)).OfType<Clock>().Distinct().ToList();
        if (found is not [var clock]) return null;
        // "từ 8h đến 11h sáng": the part of day said once, after the end, covers the start too.
        var endPart = end?.Groups["ap"].Value;
        if (clock.Ambiguous && endPart is "sang" or "trua" or "chieu" or "dem"
            && int.Parse(starts[0].Groups["a"].Value) <= int.Parse(end!.Groups["a"].Value))
            return Read(starts[0], original, endPart) ?? clock;
        return clock;
    }

    private static Clock? Read(Match m, string original, string? inheritedPart = null)
    {
        var h = int.Parse(m.Groups["a"].Value);
        if (h > 24) return null;
        var minutes = m.Groups["am"].Success ? int.Parse(m.Groups["am"].Value) : m.Groups["half"].Success ? 30 : 0;
        var part = inheritedPart ?? m.Groups["ap"].Value;

        // Folding merges "tối" (evening) and "tới" (coming): the diacritics decide; with none, "tối nay" is still the evening.
        if (part == "toi" && (ComingRegex().IsMatch(original) || (!EveningRegex().IsMatch(original) && !m.Groups["nay"].Success)))
            part = "";

        var ambiguous = h is >= 1 and <= 11 && part == "";
        if (h < 12 && (part is "chieu" or "toi" || (part == "trua" && h < 6) || (part == "dem" && h >= 6))) h += 12;
        return new(h % 24 * 60 + minutes, ambiguous);
    }
}
