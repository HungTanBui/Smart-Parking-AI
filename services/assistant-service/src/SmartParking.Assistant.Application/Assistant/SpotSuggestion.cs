using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>A reply the server builds from Backend data instead of the model, with the button it comes with.</summary>
public sealed record ServerAnswer(string Reply, AssistantAction? Action = null);

/// <summary>
/// "Gợi ý chỗ đỗ tối ưu ở bãi X" (also the "Chỗ tối ưu (AI)" button of the lot page): the best free slot of that lot, picked by the
/// server from the live slots and the user's vehicles, answered without the model. Model v6 was never trained on slots, and a
/// made-up slot code would send the driver to a taken spot.
/// </summary>
public static partial class SpotSuggestion
{
    // On folded text: "cho do toi uu", "goi y (cho minh) cho do", "nen do cho nao", "cho nao tot nhat"
    [GeneratedRegex(@"\b(?:(?:cho|o) (?:do )?toi uu|(?:goi y|de xuat|chon)(?: giup)?(?: cho)?(?: (?:minh|toi|tui|em))? (?:mot )?(?:cho|o) (?:do|trong|tot)|" +
                    @"nen do (?:o )?(?:cho|o) nao|(?:cho|o) (?:do )?(?:nao )?tot nhat)\b")]
    private static partial Regex Asked();

    /// <summary>The reply, or null when the message does not ask for a slot or does not name exactly one lot (the model handles it then).</summary>
    public static async Task<ServerAnswer?> AnswerAsync(string message, ToolContext context, IParkingBackendClient backend, ILogger logger, CancellationToken ct)
    {
        if (!Asked().IsMatch(TextSearch.Fold(message))) return null;
        if (LotNameMatcher.FindMentioned(message, await backend.GetParkingLotsAsync(ct)) is not [var lot]) return null;

        IReadOnlyList<LotSlot> slots;
        try
        {
            slots = await backend.GetLotSlotsAsync(lot.Id, ct);
        }
        catch (BackendFeatureUnavailableException ex)
        {
            return new ServerAnswer($"Xin lỗi bạn nhé, phần {ex.Feature} mình chưa hỗ trợ được vì hệ thống đang hoàn thiện tính năng này.", null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the slots of lot {LotId}", lot.Id);
            return new ServerAnswer("Mình chưa lấy được tình trạng các ô của bãi, bạn thử lại sau ít phút nhé.", null);
        }

        return Choose(lot, await VehiclesAsync(context, backend, logger, ct), slots, context.IsAuthenticated);
    }

    /// <summary>Vehicles only steer the choice (EV slot), so a Vehicle service failure falls back to a standard slot.</summary>
    private static async Task<IReadOnlyList<VehicleInfo>> VehiclesAsync(ToolContext context, IParkingBackendClient backend, ILogger logger, CancellationToken ct)
    {
        if (context.UserId is not { } userId) return [];
        try
        {
            return await backend.GetUserVehiclesAsync(userId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the vehicles of user {UserId}; suggesting a standard slot", userId);
            return [];
        }
    }

    /// <summary>
    /// Only standard slots, or an EV charging slot for an electric car (VIP, accessible and monthly-pass slots belong to their users).
    /// Order: matching EV slot → near the elevator → lower floor → zone and slot number.
    /// </summary>
    internal static ServerAnswer Choose(ParkingLotInfo lot, IReadOnlyList<VehicleInfo> vehicles, IReadOnlyList<LotSlot> slots, bool signedIn = true)
    {
        if (slots.Count == 0)
            return new ServerAnswer($"{lot.Name} chưa có sơ đồ ô trên hệ thống nên mình chưa chỉ được ô cụ thể.", null);

        var accepted = vehicles.Where(v => lot.VehicleTypes.Contains(v.VehicleType)).ToList();
        if (vehicles.Count > 0 && accepted.Count == 0)
            return new ServerAnswer($"{lot.Name} chỉ nhận {string.Join(", ", lot.VehicleTypes.Select(VehicleCategories.Label))}, " +
                              $"chưa nhận {VehicleCategories.Label(vehicles[0].VehicleType)} như xe của bạn.", null);

        var ev = accepted.FirstOrDefault(v => v.IsElectric);
        var candidates = slots
            .Where(s => s.IsFree && (s.Type == LotSlotType.Standard || (ev is not null && s.Type == LotSlotType.EvCharging)))
            .OrderByDescending(s => s.Type == LotSlotType.EvCharging)
            .ThenByDescending(s => s.IsNearElevator)
            .ThenBy(s => s.FloorNumber)
            .ThenBy(s => s.ZoneName, StringComparer.Ordinal)
            .ThenBy(s => s.Number)
            .ToList();
        if (candidates is not [var best, ..])
            return new ServerAnswer($"{lot.Name} hiện không còn ô trống phù hợp với xe của bạn. Bạn thử bãi khác nhé.", null);

        var reasons = new List<string> { "đang trống" };
        if (best.Type == LotSlotType.EvCharging) reasons.Add($"có trụ sạc cho xe điện {ev!.PlateNumber}");
        if (best.IsNearElevator) reasons.Add("gần thang máy");
        if (slots.Select(s => s.FloorNumber).Distinct().Count() > 1 && best.FloorNumber == candidates.Min(s => s.FloorNumber))
            reasons.Add("ở tầng thấp nhất còn chỗ");

        // Floor names already carry parentheses ("Tầng G (Tầng trệt)"), so no parentheses around the location.
        var reply = $"Mình gợi ý ô **{best.Code}** ở {best.ZoneName}, {best.FloorName} – {lot.Name}: {string.Join(", ", reasons)}. " +
                    "Mình đánh dấu ô này trên sơ đồ bãi cho bạn nhé.";
        if (vehicles.Count == 0)
            reply += signedIn
                ? " Bạn thêm xe ở trang Xe của tôi thì lần sau mình chọn theo xe của bạn (ví dụ ô có trụ sạc cho xe điện)."
                : " Bạn đăng nhập thì mình chọn theo xe của bạn (ví dụ ô có trụ sạc cho xe điện).";
        return new ServerAnswer(reply, AssistantAction.SelectSlot(lot, best));
    }
}
