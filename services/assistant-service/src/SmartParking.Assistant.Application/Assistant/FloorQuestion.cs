using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// "Bãi X tầng nào còn nhiều chỗ (nhất)?" answered from the lot's per-floor counts without the model.
/// Live test 21/10/2026: model v6 read it as "which lot has the most spots" and answered "32/32 chỗ ở Tầng trệt" (wrong floor, lot total).
/// </summary>
public static partial class FloorQuestion
{
    // On folded text: "tang nao", "tang may"
    [GeneratedRegex(@"\btang (?:nao|may)\b")]
    private static partial Regex Asked();

    // "con (nhieu) cho", "con trong"
    [GeneratedRegex(@"\bcon (?:nhieu )?(?:cho|trong)\b")]
    private static partial Regex FreeSpots();

    private const string AskBackTopic = "xem tầng còn chỗ";
    private static readonly string AskBackPrefix = $"Bạn muốn {AskBackTopic} ở bãi nào?";

    /// <summary>A floor question, or the lot name answering our "which lot?" (see <see cref="Answer"/>).</summary>
    public static bool IsAsked(string message, string? previousReply = null) =>
        Asked().IsMatch(TextSearch.Fold(message)) || previousReply?.StartsWith(AskBackPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// The reply, or null when the message does not ask about floors of exactly one lot that has per-floor counts.
    /// A free-spots question without a lot uses the lot of <paramref name="previousReply"/>, else asks back which lot.
    /// </summary>
    public static string? Answer(string message, IReadOnlyList<ParkingLotInfo> lots, string? previousReply = null)
    {
        var answersAskBack = previousReply?.StartsWith(AskBackPrefix, StringComparison.Ordinal) == true;
        if (!Asked().IsMatch(TextSearch.Fold(message)) && !answersAskBack) return null;
        var named = LotNameMatcher.FindMentioned(message, lots);
        if (answersAskBack && named.Count == 0) return null;   // not a lot name: the model takes it
        // Only "which floor has free spots" asks back: "xe tôi đỗ ở tầng nào?" names no lot either and belongs to the model
        if (named.Count == 0 && !FreeSpots().IsMatch(TextSearch.Fold(message))) return null;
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
