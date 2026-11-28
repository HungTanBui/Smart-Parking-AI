using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Clock times the user states, with or without diacritics: "3 giờ chiều" = 15:00, "15h", "7h tối", "tối 8h", "sáng mai 8h",
/// "8h30", "8 giờ rưỡi", "3 gio chieu". Plan 27/11: the model kept its own guessed time of day; this lets the server take the user's.
/// "N giờ" as a stay ("gửi 3 giờ") is not a clock; "đến 11h", "ra lúc 5h" is the END of the stay, not its start.
/// 1–11 without sáng/chiều, or a bare "toi" that may be "tới" (coming) rather than "tối" (evening), is <see cref="Clock.Ambiguous"/>:
/// the caller asks back (Khôi chose 27/11).
/// </summary>
internal static partial class ClockMention
{
    /// <param name="Minutes">Minutes after midnight; for an ambiguous time, the morning reading.</param>
    public sealed record Clock(int Minutes, bool Ambiguous);

    private const string Part = "sang|trua|chieu|toi|dem";

    // Part of day before ("tối 8h", "sáng mai 8h", "chiều nay 3 giờ") or after ("8h tối", "3 giờ chiều mai") the number.
    // "(?![a-z])" after the unit: "3 hôm nữa", "tầng 2 hầm" are not clocks.
    [GeneratedRegex($@"(?:\b(?<bp>{Part})(?:\s+(?:nay|mai))?\s+)?\b(?<a>\d{{1,2}})\s*(?:gio|h)(?![a-z])(?:\s*(?<am>[0-5]\d)\b|\s+(?<half>ruoi)\b)?(?:\s+(?<ap>{Part})\b(?<nay>\s+nay)?)?(?!\s*(?:/|tieng|phut))")]
    private static partial Regex ClockRegex();

    // "gửi 3 giờ", "trong 2h", "thêm 2 giờ": a stay, not a clock.
    [GeneratedRegex(@"\b(?:gui|trong|them)\s*$")]
    private static partial Regex StayPrefixRegex();

    // "đến 11h", "tới 11h", "ra lúc 5h", "về lúc 9h": the end of the stay.
    [GeneratedRegex(@"\b(?<w>den|toi|ra|ve)(?:\s+(?:luc|vao))?\s*$")]
    private static partial Regex EndPrefixRegex();

    // A short reply naming only the part of day, after "3 giờ sáng hay chiều?": "chiều", "buổi tối", "chiều nhé".
    [GeneratedRegex($@"^\s*(?:buoi\s+)?(?<p>{Part})\b(?:\s+(?:nhe|a|nha|ban|ak))*\s*[.!]?\s*$")]
    private static partial Regex BarePartRegex();

    [GeneratedRegex(@"\b(?:bay gio|ngay lap tuc|hien tai|luc nay)\b")]
    internal static partial Regex NowRegex();

    /// <summary>The single start time in the message; null when none, or when two different ones are named.</summary>
    public static Clock? Find(string? userMessage) => Scan(userMessage).Start;

    /// <summary>The end of the stay the user states ("đến 11h trưa", "ra lúc 5 giờ chiều"); null when none.</summary>
    public static Clock? FindEnd(string? userMessage) => Scan(userMessage).End;

    /// <summary>
    /// The start the conversation settled on: the latest message with a start clock, its part of day taken from a later bare reply
    /// ("3 giờ" … "chiều") when it had none. Messages oldest first.
    /// </summary>
    public static Clock? FromConversation(IEnumerable<string?> userMessages)
    {
        string? laterPart = null;
        foreach (var message in userMessages.Reverse())
        {
            if (Scan(message, laterPart) is { Start: { } start }) return start;
            // "thôi đặt ngay bây giờ" replaces any clock said before it.
            if (NowRegex().IsMatch(TextSearch.Fold(message))) return null;
            if (BarePartRegex().Match(TextSearch.Fold(message)) is { Success: true } bare) laterPart ??= bare.Groups["p"].Value;
        }
        return null;
    }

    /// <summary>A reply that only names the part of day ("chiều"), answering an ambiguous clock asked back.</summary>
    public static bool IsBarePart(string? message) => BarePartRegex().IsMatch(TextSearch.Fold(message));

    private static (Clock? Start, Clock? End) Scan(string? userMessage, string? inheritedPart = null)
    {
        var original = (userMessage ?? "").Normalize().ToLowerInvariant();
        var folded = TextSearch.Fold(original);
        var starts = new List<Match>();
        Match? end = null;
        foreach (Match m in ClockRegex().Matches(folded))
        {
            var prefix = folded[..(m.Groups["bp"].Success ? m.Index : m.Groups["a"].Index)];
            if (StayPrefixRegex().IsMatch(prefix)) continue;
            // Folded "toi" is "tới" (until), "tối" (evening) or "tôi" (I): only "tới" ends a stay; unaccented, it does only after a start.
            var toi = m.Groups["bp"].Value == "toi" ? m.Groups["bp"]
                : EndPrefixRegex().Match(prefix) is { Success: true } e ? e.Groups["w"] : null;
            var isEnd = toi is null ? false
                : toi.Value != "toi" || Accent(original, folded, toi.Index) switch { "tới" => true, "toi" => starts.Count > 0, _ => false };
            if (isEnd) end ??= m;
            else starts.Add(m);
        }

        var found = starts.Select(m => Read(m, original, folded, inheritedPart)).OfType<Clock>().Distinct().ToList();
        var endClock = end is null ? null : Read(end, original, folded, null);
        if (found is not [var clock]) return (null, endClock);
        // "từ 8h đến 11h sáng": the part of day said once, after the end, covers the start too.
        var endPart = PartOf(end, original, folded);
        if (clock.Ambiguous && endPart is "sang" or "trua" or "chieu" or "dem"
            && int.Parse(starts[0].Groups["a"].Value) <= int.Parse(end!.Groups["a"].Value))
            clock = Read(starts[0], original, folded, endPart) ?? clock;
        return (clock, endClock);
    }

    private static Clock? Read(Match m, string original, string folded, string? inheritedPart)
    {
        var h = int.Parse(m.Groups["a"].Value);
        if (h > 24) return null;
        var minutes = m.Groups["am"].Success ? int.Parse(m.Groups["am"].Value) : m.Groups["half"].Success ? 30 : 0;
        var part = PartOf(m, original, folded) ?? inheritedPart ?? "";

        var ambiguous = h is >= 1 and <= 11 && part == "";
        if (h < 12 && (part is "chieu" or "toi" || (part == "trua" && h < 6) || (part == "dem" && h >= 6))) h += 12;
        return new(h % 24 * 60 + minutes, ambiguous);
    }

    /// <summary>The part of day said with this clock; a "toi" that is not "tối" (evening) does not count.</summary>
    private static string? PartOf(Match? m, string original, string folded)
    {
        if (m is null) return null;
        foreach (var g in new[] { m.Groups["ap"], m.Groups["bp"] })
        {
            if (!g.Success) continue;
            if (g.Value != "toi") return g.Value;
            // Without diacritics, "toi nay" is still the evening; a bare "toi" may be "tới".
            if (IsEvening(original, folded, g.Index) || (g == m.Groups["ap"] && m.Groups["nay"].Success)
                || (g == m.Groups["bp"] && folded.AsSpan(g.Index + 3).TrimStart().StartsWith("nay"))) return "toi";
        }
        return null;
    }

    /// <summary>The folded "toi" at <paramref name="index"/> was typed as "tối" (evening).</summary>
    private static bool IsEvening(string original, string folded, int index) => Accent(original, folded, index) == "tối";

    /// <summary>How the folded word at <paramref name="index"/> was typed ("tối", "tới", "tôi", "toi"…).</summary>
    private static string Accent(string original, string folded, int index) =>
        // Folding keeps one char per precomposed letter, so positions line up; if they don't, the spelling is unknown.
        original.Length == folded.Length && index >= 0 && index + 3 <= original.Length ? original.Substring(index, 3) : "";
}
