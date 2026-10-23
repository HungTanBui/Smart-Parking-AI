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

    public static bool IsAsked(string message) => Asked().IsMatch(TextSearch.Fold(message));

    /// <summary>The reply, or null when the message does not ask about floors of exactly one lot that has per-floor counts.</summary>
    public static string? Answer(string message, IReadOnlyList<ParkingLotInfo> lots)
    {
        if (!IsAsked(message)) return null;
        if (LotNameMatcher.FindMentioned(message, lots) is not [{ Floors.Count: > 0 } lot]) return null;

        var all = string.Join(", ", lot.Floors.Select(f => $"{f.Floor} {f.AvailableSpots}/{f.TotalSpots}"));
        var best = lot.Floors.MaxBy(f => f.AvailableSpots)!;
        return best.AvailableSpots == 0
            ? $"{lot.Name} hiện đã hết chỗ ở tất cả các tầng ({all})."
            : $"Ở {lot.Name}, **{best.Floor}** còn nhiều chỗ trống nhất: {best.AvailableSpots}/{best.TotalSpots} chỗ. Các tầng: {all}.";
    }
}
