using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Tools;

/// <summary>
/// Repairs tool calls that DRIFT from the request using real data, BEFORE they run – no relying on the model to fix itself.
/// Random 100-case eval (09/10/2026, v3): 8/10 misses were the model guessing lot_id from digits in a lot name ("Landmark 81" → 81,
/// "24/24" → 2424); once <see cref="ToolGrounding"/> blocked it, the model read the error back and stopped (the fine-tune data teaches
/// "error → tell the user"), so the user got no draft.
/// Repairs only when the evidence is in the user's OWN message; when ambiguous (several lots share the name) ask back, never pick.
/// Write tools still only create drafts – the user sees the lot name and must tap Confirm.
/// </summary>
public sealed class ToolCallRepair(IParkingBackendClient backend)
{
    public const string AmbiguousLot = "AMBIGUOUS_LOT";
    private const int MaxCandidates = 4;
    private static readonly IReadOnlySet<int> NoLots = new HashSet<int>();

    /// <param name="Call">The call that will run (repaired or original).</param>
    /// <param name="GroundedLotIds">lot_ids the server derived from the user's message – accepted by <see cref="ToolGrounding"/>.</param>
    /// <param name="Reject">Non-null → don't run the tool, return this result to the model.</param>
    /// <param name="Note">What was repaired (debug/log); null if unchanged.</param>
    /// <param name="PlateVerified">The plate is one of the user's registered vehicles – accepted by <see cref="ToolGrounding"/>.</param>
    public sealed record Outcome(LlmToolCall Call, IReadOnlySet<int> GroundedLotIds, ToolResult? Reject = null, string? Note = null,
        bool PlateVerified = false);

    public const string VehicleChoiceNeeded = "VEHICLE_CHOICE_NEEDED";
    public const string NoRegisteredVehicle = "NO_REGISTERED_VEHICLE";
    public const string VehiclesUnavailable = "VEHICLES_UNAVAILABLE";
    public const string PlateDidYouMean = "PLATE_DID_YOU_MEAN";

    private static string PlateKey(string plate) => string.Concat(plate.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();

    /// <summary>Repairs tool arguments using the user's words and verified backend data.</summary>
    /// <param name="call">The model's proposed tool call.</param>
    /// <param name="history">The conversation messages used to ground arguments.</param>
    /// <param name="context">The current user, message, location, and time.</param>
    /// <param name="ct">The token that cancels backend requests.</param>
    /// <returns>The original or repaired call, grounding evidence, and any rejection.</returns>
    public async Task<Outcome> RepairAsync(LlmToolCall call, IReadOnlyList<LlmMessage> history, ToolContext context, CancellationToken ct)
    {
        // 1. The user names an area ("giá rẻ nhất ở quận 1") but the model searches around GPS → look up that area.
        //    Common in long conversations: the model clings to the previous turn's "near you" results.
        if (call.Name == "search_nearby_parking_lots" && context.UserMessage is { } message
            && AreaMention.Find(message, (await backend.GetParkingLotsAsync(ct)).Select(l => l.Area)) is { } area)
        {
            var args = new JsonObject { ["area_keyword"] = area };
            if (call.Arguments["only_available"] is { } onlyAvailable) args["only_available"] = onlyAvailable.DeepClone();
            return new(call with { Name = "get_parking_lots", Arguments = args }, NoLots,
                Note: $"search_nearby_parking_lots → get_parking_lots(area_keyword='{area}')");
        }

        // 1a. "Bãi gần F-Town 1" but the model searches around the user's GPS → search around that landmark instead.
        //     Model v6 was trained before the landmark directory existed, so it reads "gần <place>" as "near me".
        if (call.Name == "search_nearby_parking_lots" && ParkingLots.Landmarks.Find(context.UserMessage) is { } landmark)
        {
            var args = new JsonObject { ["area_keyword"] = landmark.Name };
            if (call.Arguments["only_available"] is { } onlyAvailable) args["only_available"] = onlyAvailable.DeepClone();
            return new(call with { Name = "get_parking_lots", Arguments = args }, NoLots,
                Note: $"search_nearby_parking_lots → get_parking_lots(area_keyword='{landmark.Name}') (landmark)");
        }

        // 1b. "Xe mình gửi ở bãi nào" but the model lists registered vehicles → locate the car (eval v6: 5/8 cases called get_my_vehicles).
        if (call.Name == "get_my_vehicles" && AsksWhereCarIs(context.UserMessage))
            return new(call with { Name = "find_my_car", Arguments = [] }, NoLots,
                Note: "get_my_vehicles → find_my_car (user asks where the car is)");

        // 1c. "Đi tới bãi X bao xa" but the model opens navigation → look up the route to answer km/minutes (eval v6: r081, r098).
        string? note = null;
        if (call.Name == "start_navigation" && Assistant.DirectionsGuard.AsksTravelOnly(context.UserMessage))
            (call, note) = (call with { Name = "get_directions" }, "start_navigation → get_directions (user asks how far, not to navigate)");

        // 1d. "Gửi 6 tháng" but the model books by the hour or prices hours → the monthly pass quote (Khôi 27/11; tool unknown to v6).
        // Only a stated length: "mình có vé tháng ở bãi A, đặt bãi B 2 tiếng" stays a booking (review 28/11)
        if (call.Name is "prepare_reservation" or "estimate_parking_fee" && MonthMention.FindLength(context.UserMessage) is { } months)
        {
            var args = new JsonObject { ["months"] = months };
            if (call.Arguments["lot_id"] is { } lot) args["lot_id"] = lot.DeepClone();
            (call, note) = (call with { Name = "get_monthly_pass_quote", Arguments = args },
                Join(note, $"{call.Name} → get_monthly_pass_quote(months={months}) (the user asks by the month)"));
        }

        // 1e. "Gửi 2 tuần" / "mỗi ngày đi làm" but the model prices one stay → compare per-day with the monthly pass (plan GĐ 5).
        if (call.Name == "estimate_parking_fee" && RegularStay(context.UserMessage) is { } stay)
        {
            var args = new JsonObject { [stay.Unit] = stay.Count };
            if (call.Arguments["lot_id"] is { } lot) args["lot_id"] = lot.DeepClone();
            (call, note) = (call with { Name = "compare_parking_plans", Arguments = args },
                Join(note, $"estimate_parking_fee → compare_parking_plans({stay.Unit}={stay.Count}) (a regular stay)"));
        }

        // 2. "Bãi #28 (lot name)" (the web "Ask the assistant" button) put the whole phrase into area_keyword (model v5) → look up by lot_id.
        if (call.Name == "get_parking_lots" && call.Arguments["lot_id"] is null
            && Regex.Match(new ToolArguments(call.Arguments).GetString("area_keyword") ?? "", @"#\s*(\d+)") is { Success: true } idMatch
            && int.TryParse(idMatch.Groups[1].Value, out var parsedId)
            && await backend.GetParkingLotAsync(parsedId, ct) is { } byId)
            return new(call with { Arguments = new JsonObject { ["lot_id"] = byId.Id } }, NoLots,
                Note: $"area_keyword '{call.Arguments["area_keyword"]}' → lot_id {byId.Id}");

        // 3. Duration differs from the user's message ("1 tiếng rưỡi" → 150) → take the user's value. A reservation the model sent
        //    without one gets it too: live run 28/11, "từ 8h đến 11h sáng mai" → no duration_minutes → "gửi trong bao lâu?".
        if ((call.Arguments["duration_minutes"] is not null || call.Name == "prepare_reservation")
            && DurationMention.Find(context.UserMessage) is { } said
            && new ToolArguments(call.Arguments).GetInt("duration_minutes") is var given && given != said)
        {
            var args = call.Arguments.DeepClone().AsObject();
            args["duration_minutes"] = said;
            call = call with { Arguments = args };
            note = Join(note, $"duration_minutes {given} → {said} (from the user's message)");
        }

        // 3b. Day differs from the one the user named ("8 giờ sáng thứ hai tới" → the next day) → that day, keeping the model's time.
        if (call.Arguments["start_time"] is not null && DayMention.Find(context.UserMessage, context.Now) is { } day
            && new ToolArguments(call.Arguments).GetDateTime("start_time") is { } start)
        {
            var wanted = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.FromTimeSpan(start.TimeOfDay)), start.Offset);
            if (day.TodayIfNotPast && wanted <= context.Now) wanted = wanted.AddDays(7);
            if (wanted.Date != start.Date)
            {
                var args = call.Arguments.DeepClone().AsObject();
                args["start_time"] = $"{wanted:yyyy-MM-dd'T'HH:mm}";
                call = call with { Arguments = args };
                note = Join(note, $"start_time {start:yyyy-MM-dd'T'HH:mm} → {wanted:yyyy-MM-dd'T'HH:mm} (from the user's message)");
            }
        }

        // 3e. Time of day differs from the one the user said ("3 giờ chiều" → 10:00) → the user's, on the date already chosen.
        //     The conversation's start, not only this message: "ra lúc 5h" is an end, "chiều" answers "3 giờ sáng hay chiều?".
        var userTexts = history.Where(m => m.IsUserText).Select(m => m.Text).ToList();
        if (userTexts.LastOrDefault() != context.UserMessage) userTexts.Add(context.UserMessage);
        var clock = ClockMention.FromConversation(userTexts);
        if (call.Arguments["start_time"] is not null && clock is { Ambiguous: false }
            && new ToolArguments(call.Arguments).GetDateTime("start_time")?.ToVietnam() is { } modelStart
            && modelStart.TimeOfDay != TimeSpan.FromMinutes(clock.Minutes))
        {
            var wanted = new DateTimeOffset(modelStart.Date.AddMinutes(clock.Minutes), modelStart.Offset);
            if (DayMention.Find(context.UserMessage, context.Now) is null && wanted < context.Now) wanted = wanted.AddDays(1);
            var args = call.Arguments.DeepClone().AsObject();
            args["start_time"] = $"{wanted:yyyy-MM-dd'T'HH:mm}";
            call = call with { Arguments = args };
            note = Join(note, $"start_time {modelStart:yyyy-MM-dd'T'HH:mm} → {wanted:yyyy-MM-dd'T'HH:mm} (clock from the user's words)");
        }

        // 3f. "ra lúc 11h" / "đến 11h" with a known start → the duration is end − start, not the model's arithmetic.
        if (call.Arguments["duration_minutes"] is not null && DurationMention.Find(context.UserMessage) is null
            && clock is { Ambiguous: false } && ClockMention.FindEnd(context.UserMessage) is { Ambiguous: false } end
            && new ToolArguments(call.Arguments).GetInt("duration_minutes") is { } givenMinutes)
        {
            var minutes = end.Minutes > clock.Minutes ? end.Minutes - clock.Minutes : end.Minutes - clock.Minutes + 24 * 60;
            if (minutes != givenMinutes)
            {
                var args = call.Arguments.DeepClone().AsObject();
                args["duration_minutes"] = minutes;
                call = call with { Arguments = args };
                note = Join(note, $"duration_minutes {givenMinutes} → {minutes} (end time from the user's message)");
            }
        }

        // 3c. Reservation → the plate is checked against the user's registered vehicles, never against loose text: a fragment such as
        //     "51" is "seen" somewhere in any lot list (26/11: "không thấy xe" for a registered car). One car → use it, several → ask.
        var plateVerified = false;
        if (call.Name == "prepare_reservation" && context.UserId is { } userId)
        {
            var plate = new ToolArguments(call.Arguments).GetString("plate_number");
            var (vehicles, failure) = await VehiclesAsync(userId, ct);
            if (failure is not null)
                return new(call, NoLots, failure, $"vehicle lookup failed ({failure.ErrorCode})");

            VehicleInfo? Registered(string? p) => vehicles.FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, p));

            // A plate typed in THIS message wins over the model's argument (the model drops or garbles plates, 26/11).
            var typed = PlateNumber.FindIn(context.UserMessage).LastOrDefault();
            if (typed is not null && Registered(typed) is null)
            {
                // One character off a registered car ("51A-123.46" for 51A-123.45): ask, never swap it in silently (plan 27/11, GĐ 3).
                if (vehicles.Where(v => TextSearch.EditDistance(PlateKey(v.PlateNumber), PlateKey(typed)) == 1).ToList() is [var near])
                    return new(call, NoLots, ToolResult.Error(PlateDidYouMean,
                        $"biển số {typed} chưa có trong danh sách xe của bạn. Ý bạn là **{near.PlateNumber}**?",
                        $"Hỏi lại người dùng có phải xe {near.PlateNumber} không; chỉ gọi lại prepare_reservation khi họ xác nhận."),
                        $"plate '{typed}' is one character off {near.PlateNumber} → ask back");
                // Not registered: the tool says so and lists the cars they do have – never "which car?" as if they had said nothing.
                if (!PlateNumber.AreEqual(typed, plate))
                    (call, note) = (WithPlate(call, typed), Join(note, $"plate_number '{plate}' → {typed} (typed by the user, not registered)"));
            }
            else if (Registered(typed ?? plate) is { } named)
            {
                if (!PlateNumber.AreEqual(named.PlateNumber, plate)) call = WithPlate(call, named.PlateNumber);
                plateVerified = true;
            }
            else
            {
                // The plate from an earlier message: unregistered → the tool says so (never swap in another car silently);
                // registered → that car. Else their only vehicle, else ask.
                if (LatestTyped(history) is { } earlier && Registered(earlier) is null)
                    return AskedWhichVehicle(history)
                        ? new(call, NoLots, AskWhichVehicle(vehicles), $"plate '{plate}': '{earlier}' was refused, no car picked yet → ask back")
                        : new(WithPlate(call, earlier), NoLots, Note: Join(note, $"plate_number '{plate}' → {earlier} (typed earlier, not registered)"));
                var chosen = LatestRegisteredTyped(history, vehicles) ?? (vehicles.Count == 1 ? vehicles[0] : null);
                if (chosen is null)
                    return new(call, NoLots, AskWhichVehicle(vehicles), $"plate '{plate}': {vehicles.Count} registered vehicles → ask back");
                call = WithPlate(call, chosen.PlateNumber);
                note = Join(note, $"plate_number '{plate}' → {chosen.PlateNumber} (registered vehicle)");
                plateVerified = true;
            }
        }

        // 4. lot_id never looked up → the lot the user named. Including get_parking_lots: "bãi 24/24" → lot_id 2424 (eval v5, r072).
        if ((ToolGrounding.LotTools.Contains(call.Name) || call.Name == "get_parking_lots") && ToolGrounding.LotId(call.Arguments) is { } guessed
            && !ToolGrounding.SeenLotIds(history).Contains(guessed) && !UserWroteLotId(context.UserMessage, guessed))
        {
            var mentioned = MentionedLots(history, await backend.GetParkingLotsAsync(ct));
            if (mentioned.Count == 1)
            {
                var lot = mentioned[0];
                var args = call.Arguments.DeepClone().AsObject();
                args["lot_id"] = lot.Id;
                return new(call with { Arguments = args }, new HashSet<int> { lot.Id },
                    Note: Join(note, $"lot_id {guessed} → {lot.Id} ({lot.Name}, named by the user)"), PlateVerified: plateVerified);
            }
            if (mentioned.Count > 1)
                return new(call, NoLots, AskWhichLot(mentioned, context), $"lot_id {guessed}: {mentioned.Count} lots share the name → ask back");
        }

        return new(call, NoLots, Note: note, PlateVerified: plateVerified);
    }

    /// <summary>No vehicle, or several and the user has not said which: ask, listing the plates so the next call is grounded.</summary>
    private static ToolResult AskWhichVehicle(IReadOnlyList<VehicleInfo> vehicles) => vehicles.Count == 0
        ? ToolResult.Error(NoRegisteredVehicle,
            "bạn chưa có xe nào đã đăng ký. Bạn thêm xe ở mục \"Xe của tôi\" rồi mình đặt chỗ giúp nhé.",
            "Không đặt chỗ và không hỏi biển số: người dùng cần đăng ký xe trước.")
        : new ToolResult
        {
            Success = false,
            ErrorCode = VehicleChoiceNeeded,
            ErrorMessage = $"bạn muốn đặt chỗ cho xe nào: {string.Join(" hay ", vehicles.Select(Describe))}? Bạn trả lời bằng biển số xe giúp mình nhé.",
            NextStep = "Hỏi người dùng chọn một xe trong danh sách, rồi gọi lại prepare_reservation với đúng plate_number của xe đó.",
            Data = new { vehicles = vehicles.Select(v => new { plate_number = v.PlateNumber, brand = v.Brand, model = v.Model }) }
        };

    private static string Describe(VehicleInfo v) =>
        $"{v.Brand} {v.Model}".Trim() is { Length: > 0 } name ? $"{v.PlateNumber} ({name})" : v.PlateNumber;

    /// <summary>
    /// A Vehicle service failure must not fail the whole turn with a 500, nor fall back to the tool asking for a plate again – so
    /// it becomes an error that says what happened: the Backend's own reason (RATE_LIMITED...) or "try again later".
    /// </summary>
    private async Task<(IReadOnlyList<VehicleInfo> Vehicles, ToolResult? Failure)> VehiclesAsync(string userId, CancellationToken ct)
    {
        try { return (await backend.GetUserVehiclesAsync(userId, ct), null); }
        catch (BackendRejectedException ex) { return ([], ToolResult.Error(ex.ErrorCode, ex.Message, "Không hỏi biển số; báo đúng lý do này.")); }
        catch (Exception ex) when (ex is not OperationCanceledException and not BackendSessionExpiredException)
        {
            return ([], ToolResult.Error(VehiclesUnavailable, "mình chưa lấy được danh sách xe của bạn lúc này. Bạn thử lại sau ít phút nhé.",
                "Không hỏi biển số; nhờ người dùng thử lại sau."));
        }
    }

    /// <summary>
    /// The registered car the user named most recently. Only the user's own words count: a vehicle list in a tool result names every
    /// car, not the chosen one; an earlier unregistered plate is ignored once they pick from the list.
    /// </summary>
    private static VehicleInfo? LatestRegisteredTyped(IReadOnlyList<LlmMessage> history, IReadOnlyList<VehicleInfo> vehicles) =>
        history.Where(m => m.IsUserText).Reverse()
            .SelectMany(m => PlateNumber.FindIn(m.Text).Reverse())
            .Select(p => vehicles.FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, p)))
            .FirstOrDefault(v => v is not null);

    private static string? LatestTyped(IReadOnlyList<LlmMessage> history) =>
        history.Where(m => m.IsUserText).Reverse().Select(m => PlateNumber.FindIn(m.Text).LastOrDefault()).FirstOrDefault(p => p is not null);

    /// <summary>The server already listed the cars (unregistered plate or several cars): an answer without a plate must not pick one.</summary>
    private static bool AskedWhichVehicle(IReadOnlyList<LlmMessage> history) =>
        history.Any(m => m.ToolResult?["error_code"]?.GetValue<string>() is VehicleChoiceNeeded or "VEHICLE_NOT_OWNED");

    private static LlmToolCall WithPlate(LlmToolCall call, string plate)
    {
        var args = call.Arguments.DeepClone().AsObject();
        args["plate_number"] = plate;
        return call with { Arguments = args };
    }

    /// <summary>"Bãi #28 (name)…" – the web "Ask the assistant" button writes the ID; that lot_id is not a guess.</summary>
    private static bool UserWroteLotId(string? message, int lotId) =>
        message is not null && Regex.IsMatch(message, $@"#\s*{lotId}\b");

    private static readonly string[] WhereCarPhrases = ["o dau", "bai nao", "cho nao", "tang nao", "vi tri", "tim xe"];

    /// <summary>Asks where the car is (unlike "tôi có những xe nào"): needs find_my_car, not the vehicle list.</summary>
    internal static bool AsksWhereCarIs(string? message) =>
        message is not null && TextSearch.Fold(message) is var folded && WhereCarPhrases.Any(folded.Contains);

    // "2 tuần", "10 ngày liền", "mỗi ngày", "hằng ngày": parking day after day, not one stay. A bare "đi làm" is not
    // ("đi làm về ghé gửi 2 tiếng" is one stay, review 28/11).
    private static readonly Regex RegularStayRegex = new(@"\b(?:(?<w>\d{1,2})\s+tuan|(?<d>\d{1,3})\s+ngay\s+(?:di lam|lien|lien tuc)|moi ngay|hang ngay|ngay nao cung)\b", RegexOptions.Compiled);

    internal static (string Unit, int Count)? RegularStay(string? message) =>
        RegularStayRegex.Match(TextSearch.Fold(message)) is not { Success: true } m ? null
        : m.Groups["w"].Success ? ("weeks", int.Parse(m.Groups["w"].Value))
        : m.Groups["d"].Success ? ("days", int.Parse(m.Groups["d"].Value))
        : ("days", 30);   // "mỗi ngày" with no length: a month of days, compared with one monthly pass

    private static string Join(string? first, string second) => first is null ? second : $"{first}; {second}";

    /// <summary>The get_directions call the model should have made (see <see cref="Assistant.DirectionsGuard"/>); null if not needed.</summary>
    /// <param name="context">The current message and user location.</param>
    /// <param name="turn">Messages of the current turn, including any route tool calls.</param>
    /// <param name="ct">The token that cancels the lot lookup.</param>
    /// <returns>The missing directions call, or null without a backend lookup when no route is needed.</returns>
    public async Task<LlmToolCall?> MissingDirectionsAsync(ToolContext context, IReadOnlyList<LlmMessage> turn, CancellationToken ct) =>
        Assistant.DirectionsGuard.NeedsDirections(context, turn)
            ? Assistant.DirectionsGuard.MissingDirections(context, turn, await backend.GetParkingLotsAsync(ct))
            : null;

    /// <summary>The latest user message naming a lot (this turn first, then earlier turns).</summary>
    private static IReadOnlyList<ParkingLotInfo> MentionedLots(IReadOnlyList<LlmMessage> history, IReadOnlyList<ParkingLotInfo> lots)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (!history[i].IsUserText) continue;
            var found = LotNameMatcher.FindMentioned(history[i].Text, lots);
            if (found.Count > 0) return found;
        }
        return [];
    }

    private static ToolResult AskWhichLot(IReadOnlyList<ParkingLotInfo> lots, ToolContext context)
    {
        double? Distance(ParkingLotInfo l) =>
            context.Location is { } me ? GeoMath.DistanceKm(me.Latitude, me.Longitude, l.Latitude, l.Longitude) : null;

        var candidates = lots.OrderBy(l => Distance(l) ?? 0).Take(MaxCandidates).ToList();
        var list = string.Join("; ", candidates.Select(l => Distance(l) is { } km ? $"{l.Name} ({l.Address}, cách {km:0.0} km)" : $"{l.Name} ({l.Address})"));
        return new ToolResult
        {
            Success = false,
            ErrorCode = AmbiguousLot,
            ErrorMessage = $"có {lots.Count} bãi trùng tên bạn nói: {list}. Bạn muốn chọn bãi nào?",
            NextStep = "Hỏi người dùng chọn một bãi trong danh sách, rồi dùng đúng lot_id của bãi đó.",
            Data = new { candidates = candidates.Select(l => new { lot_id = l.Id, name = l.Name, address = l.Address }) }
        };
    }
}
