using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

internal static partial class LotFactsQuestion
{
    public enum Fact { Height, Hours }

    [GeneratedRegex(@"\b(?:gioi han chieu cao|chieu cao(?: xe)? (?:toi da|gioi han)|xe cao (?:toi da|bao nhieu|may met))\b")]
    private static partial Regex HeightAsked();

    [GeneratedRegex(@"\btang\s+(?:nao|may|\d+|[bg]\d*|ham\s+\d+)\b")]
    private static partial Regex FloorSpecific();

    [GeneratedRegex(@"\b(?:gio (?:mo cua|dong cua|hoat dong)|(?:mo|dong) cua (?:luc |tu |den )?may gio)\b")]
    private static partial Regex HoursAsked();

    [GeneratedRegex(@"\b(?:bay gio|hien tai|luc nay|dang)\s+(?:co\s+|con\s+)?mo cua\b")]
    private static partial Regex CurrentStatusAsked();

    [GeneratedRegex(@"^(?:(?:the|vay)\s+)?(?:con\s+)?(?:gio mo cua|gio dong cua|gio hoat dong)(?:\s+(?:thi sao|the nao|vay|a))?$")]
    private static partial Regex BareHoursQuestion();

    public static Fact? Requested(string message)
    {
        var folded = TextSearch.Fold(message);
        if (FloorSpecific().IsMatch(folded)) return null;
        if (HeightAsked().IsMatch(folded)) return Fact.Height;
        return HoursAsked().IsMatch(folded) && !CurrentStatusAsked().IsMatch(folded) ? Fact.Hours : null;
    }

    public static string Topic(Fact fact) => fact == Fact.Height ? "giới hạn chiều cao" : "giờ mở cửa";

    public static ServerAnswer Answer(Fact fact, string message, string? previousReply, IReadOnlyList<ParkingLotInfo> lots)
    {
        var named = LotNameMatcher.FindMentioned(message, lots);
        if (fact == Fact.Hours && named.Count == 0 && BareHoursQuestion().IsMatch(TextSearch.Fold(message).Trim().TrimEnd('?', '.', '!', ',').Trim()))
        {
            var previous = TextSearch.Fold(previousReply);
            // A comparison can mention several lots even if the name matcher ranks one above the others.
            named = lots.Where(lot => TextSearch.ContainsTerm(previous, TextSearch.Fold(lot.Name), wholeWord: true)).Take(2).ToList();
        }

        var topic = Topic(fact);
        if (named.Count > 1)
            return new ServerAnswer(LotNameMatcher.AskWhichLot($"xem {topic}", named));
        if (named is not [var lot])
            return new ServerAnswer($"Bạn muốn xem {topic} ở bãi nào?");
        if (fact == Fact.Hours)
            return new ServerAnswer(lot.OperatingHoursKnown && !string.IsNullOrWhiteSpace(lot.OperatingHours)
                ? $"**{lot.Name}** mở cửa {lot.OperatingHours}."
                : $"{lot.Name} chưa có thông tin {topic} trên hệ thống.");
        if (lot.HeightLimitMeters is not > 0)
            return new ServerAnswer($"{lot.Name} chưa có thông tin {topic} trên hệ thống.");

        var metres = lot.HeightLimitMeters.Value.ToString("0.############################", CultureInfo.GetCultureInfo("vi-VN"));
        return new ServerAnswer($"{lot.Name} cho xe cao tối đa **{metres} m**.");
    }
}
