using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>Time shifts and extensions stated as an offset: "lùi 1 tiếng", "dời trễ 30 phút" (later), "sớm hơn 30 phút" (earlier),
/// "kéo dài thêm 1 tiếng", "gửi thêm 2 tiếng" (extend). Read BEFORE DurationMention.Find, which would take "lùi 1 tiếng" as a 60-minute stay.</summary>
internal static partial class ShiftMention
{
    public enum Kind { Later, Earlier, Extend }

    public sealed record Shift(Kind Kind, int Minutes);

    [GeneratedRegex(@"\b(?:keo\s+dai|gia\s+han)\b")]
    private static partial Regex StrongExtendRegex();

    [GeneratedRegex(@"\b(?:som(?:\s+hon)?|len\s+som)\b")]
    private static partial Regex EarlierRegex();

    [GeneratedRegex(@"\b(?:lui|tre(?:\s+hon)?|muon\s+hon|cham\s+hon|dich)\b")]
    private static partial Regex LaterRegex();

    [GeneratedRegex(@"\bthem\b")]
    private static partial Regex ThemRegex();

    public static Shift? Find(string? userMessage)
    {
        // A clock range ("thêm từ 5g đến 7g") states endpoints, not a relative shift.
        if (DurationMention.HasClockRange(userMessage)) return null;
        if (DurationMention.Find(userMessage) is not { } minutes) return null;

        var folded = TextSearch.Fold(userMessage);
        // Strong extend words win outright; "them" only extends when no shift direction is named, and Earlier beats Later ("lùi sớm hơn").
        var kind = StrongExtendRegex().IsMatch(folded) ? Kind.Extend
            : EarlierRegex().IsMatch(folded) ? Kind.Earlier
            : LaterRegex().IsMatch(folded) ? Kind.Later
            : ThemRegex().IsMatch(folded) ? Kind.Extend
            : (Kind?)null;
        return kind is { } k ? new Shift(k, minutes) : null;
    }
}
