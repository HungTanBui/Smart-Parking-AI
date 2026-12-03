using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// "Bãi X tầng nào còn nhiều chỗ (nhất)?" answered from the lot's per-floor counts without the model.
/// Live test 21/10/2026: model v6 read it as "which lot has the most spots" and answered "32/32 chỗ ở Tầng trệt" (wrong floor, lot total).
/// </summary>
public static partial class FloorQuestion
{
    // On folded text: "tang nao", "tang may" — ignore "tầng" after "nhiều" or a digit (part of a lot name/type)
    [GeneratedRegex(@"(?<!\b(?:nhieu|\d+)\s+)\btang (?:nao|may)\b")]
    private static partial Regex Asked();

    // On folded text: explicit spot-count questions, excluding yes/no "còn chỗ không"
    [GeneratedRegex(@"\b(?:con (?:bao nhieu|may) cho(?: trong)?|(?:bao nhieu|may|so) cho trong)\b")]
    private static partial Regex AskedSpotCount();

    // Other topics, topic-change words, or booking intents belong to their own handler or the model
    [GeneratedRegex(@"\b(?:bai nao|thoi(?!\s+gian)|huy|dat (?:cho|truoc|bai|luon|di|giup|ho|dum|gium|ve|lich|ngay|lai|slot|vi tri|xe)|giu (?:cho|giup|ho|dum|gium|bai|slot|luon)|book|gia|phi|bao nhieu tien|so du|tai khoan|dia chi|o dau|duong di|chi duong|dan duong|bao xa|bao lau|cao|chieu cao|met|sac|ve thang)\b")]
    private static partial Regex OtherIntent();

    // "con (nhieu) cho", "con trong"
    [GeneratedRegex(@"\bcon (?:nhieu )?(?:cho|trong)\b")]
    private static partial Regex FreeSpots();

    private const string AskBackTopic = "xem tầng còn chỗ";
    private static readonly string AskBackPrefix = $"Bạn muốn {AskBackTopic} ở bãi nào?";

    /// <summary>A floor question, or the lot name answering our "which lot?" (see <see cref="Answer"/>).</summary>
    public static bool IsAsked(string message, string? previousReply = null)
    {
        var folded = TextSearch.Fold(message);
        if (OtherIntent().IsMatch(folded)) return false;
        return Asked().IsMatch(folded) || AskedSpotCount().IsMatch(folded)
            || previousReply?.StartsWith(AskBackPrefix, StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// The reply, or null when the message does not ask about floors of exactly one lot that has per-floor counts.
    /// A free-spots question without a lot uses the lot of <paramref name="previousReply"/>, else asks back which lot.
    /// </summary>
    public static string? Answer(string message, IReadOnlyList<ParkingLotInfo> lots, string? previousReply = null)
    {
        var folded = TextSearch.Fold(message);
        if (OtherIntent().IsMatch(folded)) return null;
        var answersAskBack = previousReply?.StartsWith(AskBackPrefix, StringComparison.Ordinal) == true;
        var askedFloor = Asked().IsMatch(folded);
        var askedSpotCount = !askedFloor && AskedSpotCount().IsMatch(folded);
        if (!askedFloor && !askedSpotCount && !answersAskBack) return null;

        var named = LotNameMatcher.FindMentioned(message, lots);
        // Strip matched lot names so "tầng" inside a lot name never triggers a floor question
        if (askedFloor && !Asked().IsMatch(named.Aggregate(folded, (t, l) => t.Replace(TextSearch.Fold(l.Name), " ", StringComparison.Ordinal))))
            return null;
        if (answersAskBack && named.Count == 0) return null;   // not a lot name: the model takes it

        if (askedSpotCount)
        {
            var target = named.Count == 0 ? LotNameMatcher.FindMentioned(previousReply, lots) : named;
            if (target is not [var spotLot]) return null;
            if (spotLot.SpotsUnknown)
                return $"{spotLot.Name} hiện chưa rõ số chỗ trống từ hệ thống, bạn thử lại sau ít phút nhé.";
            if (spotLot.Floors.Count > 0)
            {
                var free = spotLot.Floors.Sum(f => f.AvailableSpots);
                var total = spotLot.Floors.Sum(f => f.TotalSpots);
                var perFloor = string.Join("; ", spotLot.Floors.Select(f => $"{f.Floor} {f.AvailableSpots}/{f.TotalSpots}"));
                return free == 0
                    ? $"{spotLot.Name} hiện đã hết chỗ trống (0/{total} chỗ): {perFloor}."
                    : $"{spotLot.Name} hiện còn {free} chỗ trống ({free}/{total} chỗ): {perFloor}.";
            }
            return spotLot.AvailableSpots <= 0
                ? $"{spotLot.Name} hiện đã hết chỗ trống (0/{spotLot.TotalCapacity} chỗ)."
                : $"{spotLot.Name} hiện còn {spotLot.AvailableSpots} chỗ trống ({spotLot.AvailableSpots}/{spotLot.TotalCapacity} chỗ).";
        }

        // Only "which floor has free spots" asks back: "xe tôi đỗ ở tầng nào?" names no lot either and belongs to the model
        if (named.Count == 0 && !FreeSpots().IsMatch(folded)) return null;
        var mentioned = named.Count == 0 ? LotNameMatcher.FindMentioned(previousReply, lots) : named;
        if (mentioned.Count != 1 && !answersAskBack)
            return LotNameMatcher.AskWhichLot(AskBackTopic, mentioned.Count > 1 ? mentioned : lots);
        if (mentioned is not [{ Floors.Count: > 0 } lot]) return null;

        var all = string.Join(", ", lot.Floors.Select(f => $"{f.Floor} {f.AvailableSpots}/{f.TotalSpots}"));
        var best = lot.Floors.MaxBy(f => f.AvailableSpots)!;
        return best.AvailableSpots == 0
            ? $"{lot.Name} hiện đã hết chỗ ở tất cả các tầng ({all})."
            : $"Ở {lot.Name}, **{best.Floor}** còn nhiều chỗ trống nhất: {best.AvailableSpots}/{best.TotalSpots} chỗ. Các tầng: {all}.";
    }
}
