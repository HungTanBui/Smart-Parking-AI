using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>A reply the server builds from Backend data instead of the model, with the button it comes with.</summary>
public sealed record ServerAnswer(string Reply, AssistantAction? Action = null, IReadOnlyList<AssistantAction>? ExtraActions = null)
{
    /// <summary>Kept in the history instead of the reply, when the reply holds personal data the model must not see on later turns.</summary>
    public string? HistoryNote { get; init; }
}

/// <summary>
/// "Gợi ý chỗ đỗ tối ưu ở bãi X" (also the "Chỗ tối ưu (AI)" button of the lot page): the best free slot of that lot, picked by the
/// server from the live slots and the user's vehicles, answered without the model. Model v6 was never trained on slots, and a
/// made-up slot code would send the driver to a taken spot.
/// </summary>
public static partial class SpotSuggestion
{
    // On folded text: "cho do toi uu", "goi y (cho minh) cho do", "nen do cho nao", "cho nao tot nhat"
    [GeneratedRegex(@"\b(?:(?:cho|o) (?:do )?toi uu|(?:goi y|de xuat|chon)(?: giup)?(?: cho)?(?: (?:minh|toi|tui|em))? (?:mot )?(?:cho|o) (?:do|trong|tot)|" +
                    @"nen do (?:o )?(?:cho|o) nao|(?:cho|o) (?:do )?(?:nao )?tot nhat|chon (?:giup )?(?:(?:minh|toi) )?(?:mot )?o sac)\b")]
    private static partial Regex Asked();

    // A charging slot or electric car: "tru sac", "o sac", "cho co sac", "sac xe dien", "xe dien"
    [GeneratedRegex(@"\b(?:tru sac|o sac|cho (?:co )?sac|co sac|sac (?:xe dien|ev|dien)|(?:cho )?(?:xe|o to) dien)\b")]
    private static partial Regex AskedCharging();

    // A standard/non-charging car: "xe xang", "xe dau", "xe thuong", "o thuong", "khong can sac"
    [GeneratedRegex(@"\b(?:xe xang|xe dau|xe xang\s*/\s*dau|xe thuong|o thuong|khong (?:can )?sac)\b")]
    private static partial Regex AskedStandard();

    // Topic-change, booking, or other-question words mean the user is not answering our lot ask-back
    [GeneratedRegex(@"\b(?:thoi(?!\s+gian)|huy|dat (?:cho|truoc|bai|luon|di|giup|ho|dum|gium|ve|lich|ngay|lai|slot|vi tri|xe)|giu (?:cho|giup|ho|dum|gium|bai|slot|luon)|book|gia|phi|bao nhieu|dia chi|o dau|cao|met|duong|xa|lau)\b")]
    private static partial Regex AskBackTopicChange();

    /// <summary>
    /// The reply, or null when the message does not ask for a slot or the lot is unclear (the model handles it then). A follow-up that names
    /// no lot ("có trụ sạc ev không?") uses the lot of <paramref name="previousReply"/> when that reply names exactly one.
    /// </summary>
    public static async Task<ServerAnswer?> AnswerAsync(string message, string? previousReply, ToolContext context, IParkingBackendClient backend,
        ILogger logger, CancellationToken ct)
    {
        var folded = TextSearch.Fold(message);
        var wantsCharging = AskedCharging().IsMatch(folded);
        var wantsStandard = AskedStandard().IsMatch(folded);
        // "Bãi xe ngầm C" right after "Bạn muốn đỗ xe ở bãi nào?" answers that question: the slot is still what was asked
        var answersAskBack = previousReply?.StartsWith(AskBackPrefix, StringComparison.Ordinal) == true && !AskBackTopicChange().IsMatch(folded);
        var answersVehicleType = previousReply?.Contains(AskVehicleTypeMarker, StringComparison.Ordinal) == true && (wantsCharging || wantsStandard);
        if (!(Asked().IsMatch(folded) || wantsCharging || answersAskBack || answersVehicleType) || folded.Contains("bai nao")) return null;   // "bãi nào có sạc" searches lots
        var lots = await backend.GetParkingLotsAsync(ct);
        var named = LotNameMatcher.FindMentioned(message, lots);
        if (answersAskBack && named.Count == 0) return null;   // something else than a lot name: the model takes it
        var mentioned = named.Count == 0 ? LotNameMatcher.FindMentioned(previousReply, lots) : named;
        // No single lot: ask instead of letting the model guess one (Khôi 11/11: the chat chips no longer name a lot).
        // "... gần Bến Thành" names a place, not a lot: the model searches lots near it.
        // No lot named at all: pick one for the user instead of listing every lot (Khôi 02/12: support the user as far as possible).
        string? pickedWhy = null;
        if (mentioned.Count == 0 && Asked().IsMatch(folded) && !NearPlace().IsMatch(folded)
            && await PickLotAsync(lots, context, backend, ct) is { } picked)
            (mentioned, pickedWhy) = ([picked.Lot], picked.Why);
        if (mentioned.Count != 1 && (Asked().IsMatch(folded) || answersAskBack) && !NearPlace().IsMatch(folded))
            return new ServerAnswer(LotNameMatcher.AskWhichLot(AskBackTopic, mentioned.Count > 1 ? mentioned : lots), null);
        if (mentioned is not [var lot]) return null;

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

        // "bãi B có trụ sạc không?" only asks whether there is one (team audit 29/10: Navi picked a slot nobody asked for);
        // right after a suggestion it means "an EV slot instead" (live test 22/10)
        var pickSlot = Asked().IsMatch(folded) || answersAskBack || answersVehicleType || previousReply?.Contains(PickedPrefix, StringComparison.Ordinal) == true;
        var answer = Choose(lot, await VehiclesAsync(context, backend, logger, ct), slots, context.IsAuthenticated, wantsCharging, pickSlot, wantsStandard: wantsStandard);
        return pickedWhy is null || (answer.Action is null && answer.ExtraActions is not { Count: > 0 })
            ? answer
            : answer with { Reply = $"{pickedWhy}\n{answer.Reply}" };
    }

    private const double PickRadiusKm = 30;

    /// <summary>
    /// The lot to suggest when the user names none: the nearest open lot with free spots when the device sent a position,
    /// else the open lot with the most free spots. Null when no lot is open with a free spot (the caller asks back then).
    /// </summary>
    internal static async Task<(ParkingLotInfo Lot, string Why)?> PickLotAsync(IReadOnlyList<ParkingLotInfo> lots, ToolContext context,
        IParkingBackendClient backend, CancellationToken ct)
    {
        static bool Usable(ParkingLotInfo l) => l.IsOpenNow && !l.SpotsUnknown && l.AvailableSpots > 0;
        if (context.Location is { } here
            && (await backend.SearchNearbyLotsAsync(here, PickRadiusKm, ct)).Where(n => Usable(n.Lot)).MinBy(n => n.DistanceKm) is { } near)
            return (near.Lot, $"Bạn chưa chọn bãi nên mình chọn **{near.Lot.Name}**, bãi đang mở gần bạn nhất (khoảng {near.DistanceKm:0.#} km), còn {near.Lot.AvailableSpots} chỗ trống.");
        return lots.Where(Usable).MaxBy(l => l.AvailableSpots) is { } most
            ? (most, $"Bạn chưa chọn bãi nên mình chọn **{most.Name}**, bãi đang mở còn nhiều chỗ trống nhất ({most.AvailableSpots} chỗ). Bạn muốn bãi khác thì nhắn tên bãi nhé.")
            : null;
    }

    /// <summary>Vehicles only steer the choice (EV slot), so a Vehicle service failure falls back to a standard slot.</summary>
    private static async Task<IReadOnlyList<VehicleInfo>> VehiclesAsync(ToolContext context, IParkingBackendClient backend, ILogger logger, CancellationToken ct)
    {
        if (context.UserId is not { } userId) return [];
        try
        {
            return await backend.GetUserVehiclesAsync(userId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not read the vehicles of user {UserId}; suggesting a standard slot", userId);
            return [];
        }
    }

    /// <summary>
    /// Only standard slots, or a charging slot for an electric car or when the user asks for one (VIP, accessible and monthly-pass
    /// slots belong to their users). Order: charging slot when wanted, then by the lot's category (<see cref="LotProfiles"/>):
    /// a car park or apartment building: lower floor → shortest drive from the gate along the one-way lanes; an office, mall, hotel
    /// or station: near the elevator → lower floor → shortest walk to the elevator → shortest drive; a hospital: lower floor first
    /// (no ramps for patients), then as an office. Ties: zone and slot number.
    /// </summary>
    /// <param name="lot">The parking lot whose slots are being considered.</param>
    /// <param name="vehicles">The user's registered vehicles used to check compatibility.</param>
    /// <param name="slots">The current slots and their availability.</param>
    /// <param name="signedIn">Whether the user is authenticated.</param>
    /// <param name="wantsCharging">Whether the user explicitly asked about charging.</param>
    /// <param name="pickSlot">Whether to select a slot or only answer about charging.</param>
    /// <param name="profile">The layout profile, or null to use the lot's default profile.</param>
    /// <returns>The slot suggestion or an explanation of why no slot can be selected.</returns>
    internal static ServerAnswer Choose(ParkingLotInfo lot, IReadOnlyList<VehicleInfo> vehicles, IReadOnlyList<LotSlot> slots,
        bool signedIn = true, bool wantsCharging = false, bool pickSlot = true, LotProfile? profile = null, bool wantsStandard = false)
    {
        if (slots.Count == 0)
            return new ServerAnswer($"{lot.Name} chưa có sơ đồ ô trên hệ thống nên mình chưa chỉ được ô cụ thể.", null);

        var accepted = vehicles.Where(v => lot.VehicleTypes.Contains(v.VehicleType)).ToList();
        if (vehicles.Count > 0 && accepted.Count == 0)
            return new ServerAnswer($"{lot.Name} chỉ nhận {string.Join(", ", lot.VehicleTypes.Select(VehicleCategories.Label))}, " +
                              $"chưa nhận {VehicleCategories.Label(vehicles[0].VehicleType)} như xe của bạn.", null);

        var ev = accepted.FirstOrDefault(v => v.IsElectric);
        var hasEv = ev is not null;
        var hasStandard = accepted.Any(v => !v.IsElectric);
        var chargingSlots = slots.Where(s => s.Type == LotSlotType.EvCharging).ToList();
        var hasFreeEv = chargingSlots.Any(s => s.IsFree);
        var hasFreeStandard = slots.Any(s => s.IsFree && s.Type == LotSlotType.Standard);
        if (pickSlot && !wantsCharging && !wantsStandard && hasEv && hasStandard && hasFreeEv && hasFreeStandard)
        {
            // Mixed EV + fuel vehicles on one account: ask with quick-reply chips instead of assuming the EV every time.
            IReadOnlyList<AssistantAction> choices =
            [
                AssistantAction.QuickReply("Xe điện (có trụ sạc)", $"Gợi ý chỗ đỗ tối ưu cho xe điện ở {lot.Name}"),
                AssistantAction.QuickReply("Xe xăng / dầu (ô thường)", $"Gợi ý chỗ đỗ tối ưu cho xe xăng ở {lot.Name}"),
            ];
            return new ServerAnswer(
                $"Tài khoản của bạn có cả xe điện và xe xăng/dầu. {AskVehicleTypeMarker} tại **{lot.Name}** nhé?",
                ExtraActions: choices);
        }

        string? chargingNote = null;
        string? chargingYes = null;   // "bãi B có trụ sạc xe điện không?" is answered before the slot
        if (wantsCharging && hasFreeEv)
            chargingYes = $"{lot.Name} có {chargingSlots.Count} ô sạc xe điện, còn {chargingSlots.Count(s => s.IsFree)} ô trống.";
        else if (wantsCharging && chargingSlots.Count == 0)
            chargingNote = $"{lot.Name} không có ô sạc xe điện.";
        else if (wantsCharging && !hasFreeEv)
            chargingNote = $"{lot.Name} có {chargingSlots.Count} ô sạc xe điện nhưng hiện đều đang có xe.";

        if (wantsCharging && !pickSlot)
            return new ServerAnswer(
                $"{chargingYes ?? chargingNote} Bạn muốn mình chọn giúp một ô sạc trống thì nhắn \"chọn ô sạc ở {lot.Name}\" nhé.", null);

        var charging = wantsCharging || (!wantsStandard && ev is not null);
        profile ??= LotProfiles.For(lot);
        var elevatorFirst = profile.PrefersElevator && profile.Category != LotCategory.Hospital;
        var candidates = slots
            .Where(s => s.IsFree && (s.Type == LotSlotType.Standard || (charging && s.Type == LotSlotType.EvCharging)))
            .OrderByDescending(s => s.Type == LotSlotType.EvCharging)
            .ThenByDescending(s => elevatorFirst && s.IsNearElevator)
            .ThenBy(s => s.FloorNumber)
            .ThenByDescending(s => profile.PrefersElevator && s.IsNearElevator)
            .ThenBy(s => profile.PrefersElevator ? profile.WalkToElevator(s) ?? float.MaxValue : 0)
            .ThenBy(s => profile.DriveDistance(s) ?? float.MaxValue)
            .ThenBy(s => s.ZoneName, StringComparer.Ordinal)
            .ThenBy(s => s.Number)
            .ToList();
        if (candidates is not [var best, ..])
            return new ServerAnswer(Join(chargingNote, $"{lot.Name} hiện không còn ô trống phù hợp với xe của bạn. Bạn thử bãi khác nhé."), null);

        // Warm wording (Khôi asked for a caring, flattering tone), but every reason states a fact of the slot
        var reasons = new List<string> { "Ô đang trống sẵn chờ bạn" };
        if (best.Type == LotSlotType.EvCharging)
            // No plate number: the reply is kept in the conversation history and read aloud by TTS
            reasons.Add(ev is not null
                ? "Có trụ sạc để xe điện của bạn vừa gửi vừa sạc đầy pin"
                : "Có trụ sạc xe điện, bạn vừa gửi xe vừa sạc đầy pin");
        if (best.IsNearElevator) reasons.Add("Sát thang máy nên bạn đi lại nhẹ nhàng, không phải đi bộ xa");
        if (slots.Select(s => s.FloorNumber).Distinct().Count() > 1 && best.FloorNumber == candidates.Min(s => s.FloorNumber))
            reasons.Add("Ở tầng gần lối vào nhất còn chỗ nên vào ra nhanh, khỏi lòng vòng qua dốc");
        // Each reason holds only where it ranked the pick: the elevator in a building-first lot, the drive in a car park
        // (or after the elevator ran out of slots with a position to compare)
        var byElevatorWalk = profile.PrefersElevator && profile.WalkToElevator(best) is not null;
        if (!best.IsNearElevator && best.Type != LotSlotType.EvCharging && byElevatorWalk)
            reasons.Add("Gần thang máy lên tòa nhà nhất trong các ô trống ở tầng này, bạn đi bộ ít nhất");
        else if (!best.IsNearElevator && best.Type != LotSlotType.EvCharging && profile.DriveDistance(best) is not null)
            reasons.Add(profile.OneWayLanes.Length > 0
                ? "Gần cổng vào nhất theo chiều xe chạy trong các ô trống ở tầng này, chạy vào là tới, khỏi vòng cả bãi"
                : "Gần cổng vào nhất trong các ô trống ở tầng này, chạy vào là tới, khỏi lòng vòng tìm chỗ");
        else if (reasons.Count == 1 && best.Number == candidates.Where(s => s.ZoneName == best.ZoneName).Min(s => s.Number))
            reasons.Add($"Nằm đầu dãy {best.ZoneName} nên rất dễ tìm");

        // Separate blocks (Khôi, 22/10: one long paragraph was hard to read); the chat renders lines, "-" lists and **bold**.
        // Floor names already carry parentheses ("Tầng G (Tầng trệt)"), so no parentheses around the location.
        var lines = new List<string>
        {
            $"{PickedPrefix} **{best.Code}** ở {best.ZoneName}, {best.FloorName} – {lot.Name}.",
            "**Vì sao chọn ô này:**",
        };
        lines.AddRange(reasons.Select(r => $"- {r}"));
        // the short tariff only; the monthly pass and surge cap are for a price question
        if (lot.PriceNote is { } price and not "chưa có bảng giá")
        {
            lines.Add("**Giá gửi xe:**");
            lines.AddRange(price.Split("; vé tháng")[0].Split(";", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => $"- {char.ToUpper(p[0])}{p[1..]}"));
        }
        lines.Add("Mình đánh dấu sẵn ô này trên sơ đồ rồi, chúc bạn đỗ xe thật thuận lợi nhé!");
        if (vehicles.Count == 0 && !wantsCharging)
            lines.Add(signedIn
                ? "Bạn thêm xe ở trang Xe của tôi thì lần sau mình chọn theo xe của bạn (ví dụ ô có trụ sạc cho xe điện)."
                : "Bạn đăng nhập thì mình chọn theo xe của bạn (ví dụ ô có trụ sạc cho xe điện).");
        var reply = string.Join("\n", lines);
        return new ServerAnswer(Join(chargingNote is null ? chargingYes : chargingNote + " Mình gợi ý ô thường thay thế.", reply), AssistantAction.SelectSlot(lot, best));
    }

    private const string PickedPrefix = "Mình đã chọn cho bạn ô";
    private const string AskBackTopic = "đỗ xe";
    private const string AskVehicleTypeMarker = "Hôm nay bạn đi loại xe nào để mình gợi ý đúng ô tối ưu";
    private static readonly string AskBackPrefix = $"Bạn muốn {AskBackTopic} ở bãi nào?";

    [GeneratedRegex(@"\bgan\b")]
    private static partial Regex NearPlace();

    private static string Join(string? first, string second) => first is null ? second : $"{first}\n{second}";
}
