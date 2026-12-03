using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using static SmartParking.Assistant.Application.Tools.BookingPhrases;

namespace SmartParking.Assistant.Application.Tools;

/// <summary>
/// Repairs tool calls that DRIFT from the request using real data, BEFORE they run – no relying on the model to fix itself.
/// Random 100-case eval (09/10/2026, v3): 8/10 misses were the model guessing lot_id from digits in a lot name ("Landmark 81" → 81,
/// "24/24" → 2424); once <see cref="ToolGrounding"/> blocked it, the model read the error back and stopped (the fine-tune data teaches
/// "error → tell the user"), so the user got no draft.
/// Repairs only when the evidence is in the user's OWN message; when ambiguous (several lots share the name) ask back, never pick.
/// Write tools still only create drafts – the user sees the lot name and must tap Confirm.
/// </summary>
public sealed class ToolCallRepair(IParkingBackendClient backend, ILogger<ToolCallRepair>? logger = null)
{
    public const string AmbiguousLot = "AMBIGUOUS_LOT";
    public const string BookingIdUnknown = "BOOKING_ID_UNKNOWN";

    /// <summary>The booking id appears in a tool result or a user message of the history (the model did not make it up).</summary>
    /// Only an id field of a tool result (get_my_reservations, a created reservation) or "#5" / "mã 5" typed by the user counts:
    /// a bare number is often an hour, a price or a lot id ("từ 5g đến 9g", review 03/12).
    internal static bool BookingIdSeen(int id, IReadOnlyList<LlmMessage> history) =>
        history.Any(m => m.IsUserText
            ? Regex.IsMatch(TextSearch.Fold(m.Text), $@"(?:#\s*|\bma\s+(?:dat\s+cho\s+)?#?\s*){id}(?!\d)")
            : HasIdField(m.ToolResult, id));


    private static readonly HashSet<string> IdFields = ["reservation_id", "reservationId", "id", "code"];

    private static bool HasIdField(JsonNode? node, int id) => node switch
    {
        JsonObject obj => obj.Any(p => (IdFields.Contains(p.Key) && p.Value is JsonValue v
                                        && (v.TryGetValue<int>(out var n) ? n == id : v.TryGetValue<string>(out var s) && s == id.ToString()))
                                       || HasIdField(p.Value, id)),
        JsonArray array => array.Any(item => HasIdField(item, id)),
        _ => false
    };
    private const int MaxCandidates = 4;
    private static readonly IReadOnlySet<int> NoLots = new HashSet<int>();

    /// <param name="Call">The call that will run (repaired or original).</param>
    /// <param name="GroundedLotIds">lot_ids the server derived from the user's message – accepted by <see cref="ToolGrounding"/>.</param>
    /// <param name="Reject">Non-null → don't run the tool, return this result to the model.</param>
    /// <param name="Note">What was repaired (debug/log); null if unchanged.</param>
    /// <param name="PlateVerified">The plate is one of the user's registered vehicles – accepted by <see cref="ToolGrounding"/>.</param>
    public sealed record Outcome(LlmToolCall Call, IReadOnlySet<int> GroundedLotIds, ToolResult? Reject = null, string? Note = null,
        bool PlateVerified = false, bool TimesFromSlots = false);

    public const string VehicleChoiceNeeded = "VEHICLE_CHOICE_NEEDED";
    public const string NoRegisteredVehicle = "NO_REGISTERED_VEHICLE";
    public const string VehiclesUnavailable = "VEHICLES_UNAVAILABLE";
    public const string PlateDidYouMean = "PLATE_DID_YOU_MEAN";
    public const string LotsUnavailable = "LOTS_UNAVAILABLE";

    /// <summary>
    /// A Parking service failure (500, timeout) while checking the lot must not fail the whole turn with a 500 (QA 02/12, ENV-1):
    /// null → the caller skips the repair or tells the user to try again.
    /// </summary>
    private async Task<IReadOnlyList<ParkingLotInfo>?> LotsAsync(CancellationToken ct)
    {
        try { return await backend.GetParkingLotsAsync(ct); }
        // A 4xx with the Backend's own reason (RATE_LIMITED...) still reaches the user through ApiExceptionHandler
        catch (Exception ex) when (ex is not BackendSessionExpiredException and not BackendRejectedException && !ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Lot lookup failed while repairing a tool call");
            return null;
        }
    }

    /// <summary>The value read from the newest user message that states one (this turn first, then earlier turns).</summary>
    private static T? LatestUserValue<T>(IReadOnlyList<LlmMessage> history, Func<string?, T?> read) where T : struct =>
        history.Where(m => m.IsUserText).Reverse().Select(m => read(m.Text)).FirstOrDefault(v => v is not null);

    /// <summary>
    /// The user answers or corrects the draft of the turn just before ("xe xăng á", "51g-12345", "từ 5g đến 7g") but the model replies
    /// without a tool call (QA 02/12: it copied its question, or said "bạn cần đăng nhập" to a signed-in user) → that
    /// prepare_reservation again, so <see cref="RepairAsync"/> rebuilds it from the user's words. Never after the user dropped it,
    /// asked something, or named a lot (review 02/12, C1): "gửi 2 tiếng ở bãi B hết bao nhiêu" stays the model's answer.
    /// </summary>
    /// <param name="earlier">The conversation before the current user message.</param>
    public static LlmToolCall? UnfinishedReservation(ToolContext context, IReadOnlyList<LlmMessage> earlier, TaskSlots? slots = null)
    {
        if (FollowedDraft(context, earlier, slots) is { } last)
            return new LlmToolCall($"server-reservation-{last.Id}", last.Name, last.Arguments.DeepClone().AsObject());
        // D-CM-03 (live 03/12): "khoan, đổi qua bãi xe ngoài trời B" after a draft got "Mình chưa làm được…" with no tool call →
        // that draft without its lot, so RepairAsync takes the lot from the user's words
        var folded = TextSearch.Fold(context.UserMessage);
        if (CanAnswerLotChoice(folded, context.UserMessage) && AskedLot(earlier) is { } asked
            && slots is { Flow: TaskFlow.Reservation, SideDraft: false, LotId: { Source: SlotSource.User } selected } && selected.Turn == slots.Turn)
        {
            var selectedArgs = asked.Arguments.DeepClone().AsObject();
            selectedArgs["lot_id"] = selected.Value;
            return new LlmToolCall($"server-reservation-{asked.Id}", asked.Name, selectedArgs);
        }
        if (!LotNameAttemptRegex.IsMatch(folded) || !MovesLotRegex.IsMatch(folded) || QuestionRegex.IsMatch(folded) || IsDropOnly(context.UserMessage)
            || PreviousTurn(earlier).SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation") is not { } moved)
            return null;
        var args = moved.Arguments.DeepClone().AsObject();
        args.Remove("lot_id");
        return new LlmToolCall($"server-reservation-{moved.Id}", moved.Name, args);
    }

    /// <summary>
    /// Starts a fresh prepare_reservation when the user asks to book but the model answered with plain text and no tool call.
    /// </summary>
    public static LlmToolCall? StartedReservation(ToolContext context) =>
        context.IsAuthenticated && IsBookingRequest(TextSearch.Fold(context.UserMessage))
            ? new LlmToolCall("server-reservation-new", "prepare_reservation", [])
            : null;

    /// <summary>The draft call of the previous turn when the current message only adds a car, a fuel or a time to it; else null.</summary>
    private static LlmToolCall? FollowedDraft(ToolContext context, IReadOnlyList<LlmMessage> earlier, TaskSlots? slots = null)
    {
        var previousTurn = PreviousTurn(earlier);
        if (!previousTurn.Any(m => m.ToolName == "prepare_reservation")) return null;

        var message = context.UserMessage;
        var folded = TextSearch.Fold(message);
        if (IsDropOnly(message) || QuestionRegex.IsMatch(folded)) return null;
        var otherVehicle = ChangesDraftVehicle(folded, slots, previousTurn);
        var day = DayMention.Find(message, context.Now);
        if (CancelRegex.IsMatch(folded) && !otherVehicle && !(day is not null && MovesDraftDayRegex.IsMatch(folded))) return null;
        var selectedVehicle = slots is { Flow: TaskFlow.Reservation, PlateVerified: true, Plate: { Source: SlotSource.User } vehicle }
            && vehicle.Turn == slots.Turn && SlotUpdater.MentionsVehicleChoice(folded)
            && previousTurn.LastOrDefault(m => m.ToolName == "prepare_reservation")?.ToolResult?["error_code"]?.GetValue<string>() == VehicleChoiceNeeded;
        var selectedBoth = selectedVehicle && slots!.LotId is { Source: SlotSource.User } lot && lot.Turn == slots.Turn
            && AskedLot(earlier) is not null;
        if (!selectedBoth && NamesLotRegex.IsMatch(folded)) return null;
        var adds = PlateNumber.FindIn(message).Count > 0 || ElectricMention(message) is not null
                   || DurationMention.FindStart(message, context.Now) is not null || DurationMention.FindFromNow(message, context.Now) is not null
                   || DurationMention.Find(message) is not null
                   || day is not null   // A-NR-26: "ngày mai" after the draft moves its day
                   || otherVehicle || selectedVehicle || NamesListedVehicle(folded, previousTurn);
        return adds ? previousTurn.SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation") : null;
    }

    /// <summary>The draft call of the previous turn when the server answered it with a question (lot, car, time); else null.</summary>
    private static LlmToolCall? AskedDraft(IReadOnlyList<LlmMessage> earlier) =>
        PreviousTurn(earlier).LastOrDefault(m => m.ToolName == "prepare_reservation") is { ToolResult: { } result } asked && result["error_code"] is not null
            ? PreviousTurn(earlier).SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Id == asked.ToolCallId)
            : null;

    private static LlmToolCall? OfferedDraft(IReadOnlyList<LlmMessage> previousTurn) =>
        previousTurn.LastOrDefault(m => m.ToolName == "prepare_reservation") is { } offered
            && offered.ToolResult?["status"]?.GetValue<string>() == "awaiting_user_confirmation"
            ? previousTurn.SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation" && c.Id == offered.ToolCallId)
            : null;

    /// <summary><see cref="AskedDraft"/> when its question asked for the lot (no lot, or a choice of lots); else null.</summary>
    private static LlmToolCall? AskedLot(IReadOnlyList<LlmMessage> earlier) =>
        AskedDraft(earlier) is { } asked && (ToolGrounding.LotId(asked.Arguments) is null
            || PreviousTurn(earlier).LastOrDefault(m => m.ToolName == "prepare_reservation")?.ToolResult?["data"]?["candidates"] is JsonArray)
            ? asked
            : null;


    // "bãi xe ngoài trời A", "bãi QA C": "bãi" followed by a name, not "bãi nào", "bãi gần tôi", "bãi gửi xe"
    private static readonly Regex LotNameAttemptRegex = new(@"\bbai\s+(?:xe\s+)?(?<name>(?!(?:nao|gan|nay|do|kia|khac|re|trong|ay|nhe|nha|di|gui|o)\b)[a-z0-9]+(?:\s+[a-z0-9]+){0,3})", RegexOptions.Compiled);

    private static double NameCoverage(string? message, ParkingLotInfo lot) =>
        LotNameMatcher.Distinctive(lot.Name) is { Count: > 0 } name && LotNameMatcher.Tokens(message).ToHashSet() is var said
            // "bãi B": a lot letter FindMentioned accepted after "bãi" names that lot outright
            ? name.Any(t => t.Length == 1 && said.Contains(t)) ? 1 : (double)name.Count(said.Contains) / name.Count
            : 0;

    private static bool NamesALot(string folded) =>
        LotNameAttemptRegex.Match(folded) is { Success: true } attempt && LotNameMatcher.Distinctive(attempt.Groups["name"].Value).Any(t => t.Any(char.IsLetter));

    private static List<LlmMessage> PreviousTurn(IReadOnlyList<LlmMessage> earlier) =>
        earlier.Skip(earlier.Select((m, i) => (m, i)).LastOrDefault(x => x.m.IsUserText).i).ToList();


    /// <summary>
    /// "thôi khỏi", "không đặt nữa", "huỷ đi" right after a draft or its question: the booking is dropped (golden rule 4). QA 02/12 (J):
    /// the model answered "Rất tiếc, mình cần bạn chọn xe" instead, so the server answers without it.
    /// </summary>
    /// <param name="message">The current user message.</param>
    /// <param name="earlier">The conversation before the current user message.</param>
    public static bool DropsDraft(string message, IReadOnlyList<LlmMessage> earlier) =>
        IsDropOnly(message) && PreviousTurn(earlier).Any(m => m.ToolName == "prepare_reservation");

    // "đổi sang mai", "thay xe khác", "thôi lấy xe kia", "nhầm, bãi B": a change of mind about the draft just made
    // Only with what changes after it: "đợi chút" (doi), "chuyển khoản", "mình thấy ok" (thay) are not corrections (re-review)
    private static readonly Regex ChangeRegex = new(@"\b(?:(?:doi|chuyen|thay)\s+(?:sang|thanh|qua|lai|xe|bai|gio|ngay|bang)|sua|nham|lay xe)\b", RegexOptions.Compiled);
    private static readonly Regex MovesDraftDayRegex = new(@"^(?:(?:a|thoi|khoan)[\s,]+)*(?:doi|chuyen)\s+(?:sang|qua|thanh)\b", RegexOptions.Compiled);

    private static bool ChangesDraftVehicle(string folded, TaskSlots? slots, IReadOnlyList<LlmMessage> previousTurn) =>
        slots is { Flow: TaskFlow.Reservation, DraftId: not null, PlateVerified: true, Plate: not null }
        && SlotUpdater.NamesOtherVehicle(folded)
        && OfferedDraft(previousTurn) is not null;

    /// <summary>
    /// The current message corrects the draft of the previous turn (an added car/time, or "đổi/thay/lấy xe…"): a new draft made now
    /// replaces it, so the old card must not stay confirmable (re-review r1: a click on it booked the old time).
    /// </summary>
    /// <param name="context">The current user message and time.</param>
    /// <param name="earlier">The conversation before the current user message.</param>
    public static bool CorrectsPreviousDraft(ToolContext context, IReadOnlyList<LlmMessage> earlier, TaskSlots? slots = null) =>
        TextSearch.Fold(context.UserMessage) is var folded
        && (ChangeRegex.IsMatch(folded) && PreviousTurn(earlier).Any(m => m.ToolName == "prepare_reservation")
            || (FollowedDraft(context, earlier, slots) is not null && !(AnotherRegex.IsMatch(folded) && PlateNumber.FindIn(context.UserMessage).Count > 0)));

    /// <summary>
    /// Times of the request being drafted: <see cref="CurrentRequest"/> without earlier side questions ("gửi 3 tiếng ở bãi A hết bao
    /// nhiêu" before any booking, review G-c) – a question whose turn made no draft does not lend its hours to a later booking.
    /// </summary>
    private static List<LlmMessage> CurrentTimes(IReadOnlyList<LlmMessage> history)
    {
        var request = CurrentRequest(history);
        var last = request.FindLastIndex(m => m.IsUserText);
        var from = 0;
        for (var i = 0; i < last; i++)
        {
            if (!request[i].IsUserText || TextSearch.Fold(request[i].Text) is not { } f || !QuestionRegex.IsMatch(f) || BookingRegex.IsMatch(f)) continue;
            var next = request.FindIndex(i + 1, m => m.IsUserText);
            if (!request.Skip(i + 1).Take(next - i - 1).Any(m => m.ToolName == "prepare_reservation")) from = i + 1;
        }
        return request.Skip(from).ToList();
    }

    /// <summary>
    /// Messages of the request being drafted: after the last draft the Backend accepted or the last time the user dropped a booking
    /// (review 02/12, C2) – "gửi 3 tiếng ở bãi A hết bao nhiêu" asked before must not fill the next booking's duration.
    /// </summary>
    private static List<LlmMessage> CurrentRequest(IReadOnlyList<LlmMessage> history)
    {
        var from = 0;
        // QA r4: a draft made earlier in THIS turn closed the request after the user's message, so a second
        // prepare_reservation round lost the hours the user had just typed and asked for them again
        var current = history.ToList().FindLastIndex(m => m.IsUserText);
        for (var i = 0; i < history.Count; i++)
            if ((i < current && history[i].ToolName == "prepare_reservation" && history[i].ToolResult?["error_code"] is null)
                || (history[i].IsUserText && CancelRegex.IsMatch(TextSearch.Fold(history[i].Text))))
                from = i + 1;
        return history.Skip(from).ToList();
    }

    private static List<LlmMessage> BeforeCurrentMessage(IReadOnlyList<LlmMessage> history)
    {
        var current = history.LastOrDefault(m => m.IsUserText);
        return history.TakeWhile(m => !ReferenceEquals(m, current)).ToList();
    }

    // Excludes price/policy/history/lookup phrases and reports of a past booking ("đã đặt", "thành công") that contain "đặt chỗ".
    private static readonly Regex BookingNonRequestRegex = new(@"\b(?:(?:gia|phi|xem|kiem tra|lich su|chinh sach|quy dinh)\s+(?:cac\s+)?(?:dat|giu)\s+(?:cho|truoc|bai)|(?:dat|giu)\s+cho\s+cua\s+(?:toi|minh|tui|em)|(?:da|vua|bao)\s+(?:dat|giu)|thanh cong)\b", RegexOptions.Compiled);
    // References the previous draft's time when adding another booking alongside it ("cùng giờ").
    // "bây giờ", "lúc này": the model's start is the current time the user asked for, not an invented one
    private static readonly Regex NowRegex = new(@"\b(?:bay gio|luc nay|hien tai|lien)\b", RegexOptions.Compiled);
    private static readonly Regex SameTimeRegex = new(@"\b(?:cung gio|gio cu|nhu cu|nhu tren)\b", RegexOptions.Compiled);

    private static bool IsBookingRequest(string folded) =>
        BookingRegex.IsMatch(folded) && !CancelRegex.IsMatch(folded) && !QuestionRegex.IsMatch(folded)
        && !BookingNonRequestRegex.IsMatch(folded);

    private static string? JsonString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // Recognises a brand/model answer ("xe Vios") against vehicles listed in the previous turn's question so UnfinishedReservation resumes.
    private static bool NamesListedVehicle(string folded, IReadOnlyList<LlmMessage> previousTurn)
    {
        if (previousTurn.LastOrDefault(m => m.ToolName == "prepare_reservation")?.ToolResult?["data"]?["vehicles"] is not JsonArray list)
            return false;
        var normText = SpaceOrHyphenRegex.Replace(folded, " ");
        return list.OfType<JsonObject>().Any(v =>
            MatchesVehicleTerm(normText, JsonString(v["model"])) || MatchesVehicleTerm(normText, JsonString(v["brand"])));
    }
    internal static bool IsQuestion(string? message) => QuestionRegex.IsMatch(TextSearch.Fold(message));
    // "bãi B", "đặt bãi B lúc 8h": a lot or a new booking, which the model handles
    // "đổi qua bãi B", "thôi đặt lại bãi A", "về lại bãi D": moving the draft, unlike a new "đặt bãi B lúc 8h" (review C1)
    private static readonly Regex MovesLotRegex = new(@"\b(?:doi|chuyen|(?:sang|qua)(?=\s+bai)|ve lai|quay lai|dat lai|thoi(?!\s+gian)|khoan)\b", RegexOptions.Compiled);
    // "tôi có những xe nào", "liệt kê xe": the user wants the list itself
    private static readonly Regex ListsVehiclesRegex = new(@"\b(?:xe nao|nhung xe|liet ke|danh sach xe|bao nhieu xe|xe cua toi|xem xe)\b", RegexOptions.Compiled);
    private static readonly Regex NamesLotRegex = new(@"\b(?:bai|dat)\b", RegexOptions.Compiled);

    private static bool CanAnswerLotChoice(string folded, string? message) =>
        !QuestionRegex.IsMatch(folded) && !ExplicitBrowseRegex.IsMatch(folded) && !IsDropOnly(message) && !DirectionsGuard.AsksTravelOnly(message);

    private static string PlateKey(string plate) => string.Concat(plate.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();

    /// <summary>Repairs tool arguments using the user's words and verified backend data.</summary>
    /// <param name="call">The model's proposed tool call.</param>
    /// <param name="history">The conversation messages used to ground arguments.</param>
    /// <param name="context">The current user, message, location, and time.</param>
    /// <param name="ct">The token that cancels backend requests.</param>
    /// <param name="slots">The session slots of this turn (read only); null keeps the history-only repair.</param>
    /// <param name="knownVehicles">The user's vehicles already loaded this turn, so they are not fetched twice (design N7).</param>
    /// <returns>The original or repaired call, grounding evidence, and any rejection.</returns>
    public async Task<Outcome> RepairAsync(LlmToolCall call, IReadOnlyList<LlmMessage> history, ToolContext context, CancellationToken ct,
        TaskSlots? slots = null, IReadOnlyList<VehicleInfo>? knownVehicles = null)
    {
        // 1. The user names an area ("giá rẻ nhất ở quận 1") but the model searches around GPS → look up that area.
        //    Common in long conversations: the model clings to the previous turn's "near you" results.
        if (call.Name == "search_nearby_parking_lots" && context.UserMessage is { } message
            && await LotsAsync(ct) is { } allLots && AreaMention.Find(message, allLots.Select(l => l.Area)) is { } area)
        {
            var args = new JsonObject { ["area_keyword"] = area };
            if (call.Arguments["only_available"] is { } onlyAvailable) args["only_available"] = onlyAvailable.DeepClone();
            return new(call with { Name = "get_parking_lots", Arguments = args }, NoLots,
                Note: $"search_nearby_parking_lots → get_parking_lots(area_keyword='{area}')");
        }

        // 1a. "Bãi gần F-Town 1" but the model searches around the user's GPS → search around that landmark instead.
        //     Model v6 was trained before the landmark directory existed, so it reads "gần <place>" as "near me".
        var foldedInput = TextSearch.Fold(context.UserMessage);
        var resolvedUserLotThisTurn = slots is { Flow: TaskFlow.Reservation, LotId: { Source: SlotSource.User } userLot }
            && userLot.Turn == slots.Turn && !ExplicitBrowseRegex.IsMatch(foldedInput) && !QuestionRegex.IsMatch(foldedInput)
            && !Assistant.DirectionsGuard.AsksTravelOnly(context.UserMessage);
        if (call.Name == "search_nearby_parking_lots" && !resolvedUserLotThisTurn && ParkingLots.Landmarks.Find(context.UserMessage) is { } landmark)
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

        string? note = null;
        // 1b'. "Đặt chỗ ở bãi A, 51G-12345, 17g đến 21h" (or "từ 5g đến 7g" after a draft) but the model lists the vehicles and
        //      asks which car (QA 02/12, H and E) → the draft itself; the server fills lot, car and hours from the user's words.
        var before = BeforeCurrentMessage(history);
        var followed = FollowedDraft(context, before, slots);
        var folded = TextSearch.Fold(context.UserMessage);
        var changesVehicle = ChangesDraftVehicle(folded, slots, PreviousTurn(before));
        // QA r3: "vé tháng của mình còn hạn không" went to get_my_account, which the Backend does not serve
        if (call.Name == "get_my_account" && MonthlyPassRegex.IsMatch(folded))
            return new(call with { Name = "get_my_monthly_passes", Arguments = [] }, NoLots,
                Note: "get_my_account → get_my_monthly_passes (the user asks about a monthly pass)");

        var draftedThisTurn = history.Skip(before.Count).Any(m => m.ToolName == "prepare_reservation");
        if (call.Name == "get_my_vehicles" && context.UserId is not null && !draftedThisTurn
            && (followed is not null || (BookingRegex.IsMatch(folded) && !CancelRegex.IsMatch(folded) && !BookingNonRequestRegex.IsMatch(folded))
                // D-TP-03 (live 03/12): "mik mun dac cho bai ngam c" misses BookingRegex, but the slots already read a booking
                || (slots is { Flow: TaskFlow.Reservation, SideDraft: false } && !ListsVehiclesRegex.IsMatch(folded) && !QuestionRegex.IsMatch(folded) && !CancelRegex.IsMatch(folded))
                // N-36 (live 03/12): "sang bãi xe ngoài trời D đi" after a draft moves that draft; the car was already chosen
                // "à thôi bãi xe ngầm C", "khoan, đổi qua bãi B" match CancelRegex but name the new lot: only a bare drop cancels
                || (PreviousTurn(before).Any(m => m.ToolName == "prepare_reservation") && LotNameAttemptRegex.IsMatch(folded)
                    && !QuestionRegex.IsMatch(folded) && !IsDropOnly(context.UserMessage))))
            (call, note) = (call with { Name = "prepare_reservation", Arguments = [] }, "get_my_vehicles → prepare_reservation (the user is booking)");
        // D-CM-04 (live 03/12): "thôi đặt lại bãi xe nhiều tầng A" after a draft listed the bookings ("đặt lại" read as "booked before")
        if (call.Name == "get_my_reservations" && context.UserId is not null && !draftedThisTurn
            && PreviousTurn(before).Any(m => m.ToolName == "prepare_reservation") && LotNameAttemptRegex.IsMatch(folded)
            && MovesLotRegex.IsMatch(folded) && !QuestionRegex.IsMatch(folded) && !IsDropOnly(context.UserMessage))
            (call, note) = (call with { Name = "prepare_reservation", Arguments = [] }, "get_my_reservations → prepare_reservation (the user moves the draft)");

        // Looking up "bãi B đi" after a draft must keep the booking open until the user picks one of the lots that share the name.
        if (call.Name is "get_parking_lots" or "prepare_reservation" && context.UserId is not null && !draftedThisTurn
            && slots is { Flow: TaskFlow.Reservation, SideDraft: false, DraftId: not null }
            && LotNameAttemptRegex.IsMatch(folded) && CanAnswerLotChoice(folded, context.UserMessage)
            && OfferedDraft(PreviousTurn(before)) is { } openDraft)
        {
            if (slots is { Asked: AskedSlot.Lot, LotCandidates.Count: > 1 } && await LotsAsync(ct) is { } catalog
                && slots.LotCandidates.Select(id => catalog.FirstOrDefault(l => l.Id == id)).OfType<ParkingLotInfo>().ToList() is { Count: > 1 } choices)
            {
                var args = openDraft.Arguments.DeepClone().AsObject();
                args.Remove("lot_id");
                return new(call with { Name = "prepare_reservation", Arguments = args }, NoLots, AskWhichLot(choices, context),
                    "prepare_reservation asks which lot matches the requested change");
            }

            if (call.Name == "get_parking_lots" && MovesLotRegex.IsMatch(folded) && slots.LotId is { Source: SlotSource.User } named
                && named.Turn == slots.Turn && ToolGrounding.LotId(openDraft.Arguments) != named.Value)
            {
                var args = openDraft.Arguments.DeepClone().AsObject();
                args["lot_id"] = named.Value;
                (call, note) = (call with { Name = "prepare_reservation", Arguments = args }, "get_parking_lots → prepare_reservation (the user changes the lot)");
            }
        }

        // Convert lot lookups during a booking turn to prepare_reservation unless the user asked to browse or asked travel distance.
        if (call.Name is "get_parking_lots" or "search_nearby_parking_lots" && context.UserId is not null && !draftedThisTurn
            && (followed is not null || resolvedUserLotThisTurn
                || (IsBookingRequest(folded) && !ExplicitBrowseRegex.IsMatch(folded) && !Assistant.DirectionsGuard.AsksTravelOnly(context.UserMessage))))
            (call, note) = (call with { Name = "prepare_reservation", Arguments = [] }, $"{call.Name} → prepare_reservation (the user is booking)");
        // N-33 (live 03/12): "xe 30H-777.04" answering the draft's car/lot question went to find_my_car 5 times in a row
        if (call.Name == "find_my_car" && context.UserId is not null && !draftedThisTurn && AskedDraft(before) is not null
            && !AsksWhereCarIs(context.UserMessage) && !QuestionRegex.IsMatch(folded) && !CancelRegex.IsMatch(folded))
            (call, note) = (call with { Name = "prepare_reservation", Arguments = [] }, "find_my_car → prepare_reservation (the user answers the draft's question)");

        // 1b'''. A cancellation for a booking id no tool result or user message showed (live 03/12: "à đổi thành từ 5g đến 9g" after a
        //        draft became prepare_cancellation #123456) → the draft just made, redone with the change; else ask, never pass the id on.
        if (call.Name == "prepare_cancellation" && new ToolArguments(call.Arguments).GetInt("reservation_id") is var bookingId
            && (bookingId is null || !BookingIdSeen(bookingId.Value, history)))
        {
            if (!CancelRegex.IsMatch(folded) && PreviousTurn(before).SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation") is { } draftMade)
            {
                // Nothing the server can read ("lùi 1 tiếng"): ask, never rebuild the old draft as if it were the change (review 03/12)
                if (ShiftRegex.IsMatch(folded) || (FollowedDraft(context, before) is null && !NamesLotRegex.IsMatch(folded)))
                    return new(call, NoLots, ToolResult.Error("MISSING_FIELDS", "bạn muốn đổi bản nháp sang mấy giờ (hoặc bãi, xe nào)?",
                        "Hỏi lại điều người dùng muốn đổi; không huỷ và không đoán mã đặt chỗ."), $"prepare_cancellation #{bookingId}: change not readable → ask back");
                (call, note) = (call with { Name = "prepare_reservation", Arguments = draftMade.Arguments.DeepClone().AsObject() },
                    Join(note, $"prepare_cancellation #{bookingId} → prepare_reservation (the user changes the draft just made)"));
            }
            else if (bookingId is not null)   // a missing id is the tool's own MISSING_RESERVATION_ID question
                return new(call, NoLots, ToolResult.Error(BookingIdUnknown, "mình chưa thấy mã đặt chỗ này trong các đặt chỗ của bạn. Bạn muốn huỷ đặt chỗ nào?",
                    "Không tự đoán mã đặt chỗ: gọi get_my_reservations rồi dùng đúng reservation_id trong kết quả."), $"reservation_id {bookingId}: never shown → ask back");
        }

        // 1b''. A lot named while the draft's question is open ("bãi xe nhiều tầng A") but the model looks the lot up (live 02/12, R-C:
        //       it listed free spots instead of drafting) → the open draft without its lot, so step 4 takes the lot from the user's words.
        //       Only for an open lot question and never for a lookup the user asks for ("tìm bãi ở quận 1", "chỉ đường tới bãi B").
        if (call.Name == "get_parking_lots" && context.UserId is not null && AskedLot(before) is { } asked
            && !QuestionRegex.IsMatch(folded) && !CancelRegex.IsMatch(folded) && !BrowseRegex.IsMatch(folded)
            && !Assistant.DirectionsGuard.AsksTravelOnly(context.UserMessage)
            && (NamesLotRegex.IsMatch(folded) || (await LotsAsync(ct) is { } known && LotNameMatcher.FindMentioned(context.UserMessage, known).Count > 0)))
        {
            var args = asked.Arguments.DeepClone().AsObject();
            args.Remove("lot_id");
            (call, note) = (call with { Name = "prepare_reservation", Arguments = args }, Join(note, $"{call.Name} → prepare_reservation (the user names the lot the draft asked for)"));
        }

        // 1c. "Đi tới bãi X bao xa" but the model opens navigation → look up the route to answer km/minutes (eval v6: r081, r098).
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

        // 1f. The months/plan/car said in an earlier turn left the 16-message window or the model dropped them.
        int? slotLot = null;
        if (slots is { Flow: TaskFlow.MonthlyPass } && call.Name is "get_monthly_pass_quote" or "prepare_monthly_pass")
        {
            var args = call.Arguments.DeepClone().AsObject();
            var read = new ToolArguments(args);
            var changed = new List<string>();

            void ApplyInt(string key, Slot<int>? slot)
            {
                if (slot is null) return;
                var cur = read.GetInt(key);
                if (slot.Source == SlotSource.Model ? cur is null : cur != slot.Value)
                {
                    args[key] = slot.Value;
                    changed.Add(key);
                }
            }

            ApplyInt("lot_id", slots.LotId);
            ApplyInt("months", slots.Months);
            if (slots.PlanType is { } planSlot)
            {
                var cur = read.GetString("plan_type");
                if (planSlot.Source == SlotSource.Model ? string.IsNullOrWhiteSpace(cur) : cur != planSlot.Value)
                {
                    args["plan_type"] = planSlot.Value;
                    changed.Add("plan_type");
                }
            }
            if (call.Name == "prepare_monthly_pass" && slots.Plate is { } plateSlot)
            {
                var cur = read.GetString("plate_number");
                if (plateSlot.Source == SlotSource.Model ? string.IsNullOrWhiteSpace(cur) : !PlateNumber.AreEqual(cur, plateSlot.Value))
                {
                    args["plate_number"] = plateSlot.Value;
                    changed.Add("plate_number");
                }
            }
            if (changed.Count > 0)
            {
                call = call with { Arguments = args };
                note = Join(note, $"monthly pass args from the session slots: {string.Join(", ", changed)}");
            }
            if (slots.LotId is { Source: not SlotSource.Model } trustedLot) slotLot = trustedLot.Value;
        }

        // 2. "Bãi #28 (lot name)" (the web "Ask the assistant" button) put the whole phrase into area_keyword (model v5) → look up by lot_id.
        if (call.Name == "get_parking_lots" && call.Arguments["lot_id"] is null
            && Regex.Match(new ToolArguments(call.Arguments).GetString("area_keyword") ?? "", @"#\s*(\d+)") is { Success: true } idMatch
            && int.TryParse(idMatch.Groups[1].Value, out var parsedId)
            && await backend.GetParkingLotAsync(parsedId, ct) is { } byId)
            return new(call with { Arguments = new JsonObject { ["lot_id"] = byId.Id } }, NoLots,
                Note: $"area_keyword '{call.Arguments["area_keyword"]}' → lot_id {byId.Id}");

        // 2b. "bây giờ đến 6h sáng mai mà" correcting a draft, but the model looks up directions (live test 02/12) → redo the last draft.
        var fromNow = DurationMention.FindFromNow(context.UserMessage, context.Now);
        if (fromNow is not null && call.Name is "get_directions" or "start_navigation"
            && history.SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation") is { } lastDraft)
            (call, note) = (call with { Name = lastDraft.Name, Arguments = lastDraft.Arguments.DeepClone().AsObject() },
                Join(note, $"{call.Name} → prepare_reservation (the user corrects the draft's time)"));

        // 2c. "bây giờ đến 6h sáng mai" → start now, until that clock time ("baygio den 6h sangmai" became 18:00–19:00, 02/12).
        if (fromNow is { } untilThen && (call.Name == "prepare_reservation" || (call.Name == "estimate_parking_fee" && call.Arguments["duration_minutes"] is not null)))
        {
            var args = call.Arguments.DeepClone().AsObject();
            if (call.Name == "prepare_reservation") args["start_time"] = $"{untilThen.Start:yyyy-MM-dd'T'HH:mm}";
            args["duration_minutes"] = untilThen.Minutes;
            call = call with { Arguments = args };
            note = Join(note, $"start {untilThen.Start:yyyy-MM-dd'T'HH:mm}, duration_minutes {untilThen.Minutes} (from now until the stated time)");
        }

        // 2d. A draft missing its time, or a start the model misread → the latest time the user stated, in this or an earlier turn.
        //     QA 02/12: "đặt chỗ bãi A từ 5g den 7g toi nay" then "xe xăng á" / "51g-12345" – the model dropped the hours and asked again.
        //     A correction of the previous turn's draft ("từ 5g đến 7g") keeps what that draft had and the user did not change.
        if (fromNow is null && call.Name == "prepare_reservation")
        {
            var args = call.Arguments.DeepClone().AsObject();
            var prevDraft = PreviousTurn(before).SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation");
            var sameTime = prevDraft is not null && SameTimeRegex.IsMatch(folded);
            foreach (var (key, value) in followed?.Arguments ?? [])
                if (args[key] is null) args[key] = value?.DeepClone();
            // The model drafted the answer to an open question itself ("bãi xe nhiều tầng A"): keep the car and hours already asked about,
            // never the lot (step 4 reads it from the user's words)
            var askedDraft = followed is null ? AskedDraft(before) : null;
            if (askedDraft is not null)
                foreach (var (key, value) in askedDraft.Arguments)
                    if (key != "lot_id" && args[key] is null) args[key] = value?.DeepClone();
            if (sameTime && prevDraft is not null)
                foreach (var key in new[] { "start_time", "duration_minutes" })
                    if (args[key] is null && prevDraft.Arguments[key] is { } v) args[key] = v.DeepClone();
            var inherited = followed ?? askedDraft ?? (sameTime ? prevDraft : null);
            var givenStart = new ToolArguments(args).GetDateTime("start_time");
            var times = CurrentTimes(history);
            var earlierTimes = BeforeCurrentMessage(times);
            var (earlierStart, earlierFromNow, fromNowKeptDuration) = LatestEarlierStart(earlierTimes, context.UserMessage, context.Now);
            var earlierPart = earlierTimes.Where(m => m.IsUserText).Select(m => DurationMention.PartOfDay(m.Text)).LastOrDefault(p => p != "");
            var currentStart = DurationMention.FindStart(context.UserMessage, context.Now, earlierStart ?? givenStart, earlierPart);
            var saidStart = currentStart ?? earlierFromNow?.Start ?? (givenStart is null ? earlierStart : null);
            // The last draft's start keeps "tối" once the turn that said it left the history window (live 02/12): only an exact repeat
            if (BeforeCurrentMessage(CurrentRequest(history)).SelectMany(m => m.ToolCalls).LastOrDefault(c => c.Name == "prepare_reservation")
                    is { } requestDraft && new ToolArguments(requestDraft.Arguments).GetDateTime("start_time") is { } draftStart
                && DurationMention.FindStart(context.UserMessage, context.Now, draftStart) == draftStart)
                saidStart = draftStart;
            // Keep the model's date when the user wrote a numeric date (DayMention leaves numeric dates to the model).
            if (saidStart is { } stated && stated != givenStart
                && !(givenStart is not null && DayMention.HasNumericDate(context.UserMessage)))
                args["start_time"] = $"{stated:yyyy-MM-dd'T'HH:mm}";
            // Drop model-invented start_time when no user message in the current request stated a start or carried it from a draft.
            var hasFromNow = earlierFromNow is not null;
            var anyStart = currentStart is not null || earlierStart is not null || hasFromNow
                || times.Any(m => m.IsUserText && NowRegex.IsMatch(TextSearch.Fold(m.Text))) || inherited?.Arguments["start_time"] is not null;
            if (!anyStart) args.Remove("start_time");
            var earlierMinutes = LatestUserValue(times, DurationMention.Find);
            if (currentStart is null && earlierFromNow is { } fromNowStay && fromNowKeptDuration)
                args["duration_minutes"] = fromNowStay.Minutes;
            else if (args["duration_minutes"] is null && earlierMinutes is not null)
                args["duration_minutes"] = earlierMinutes;
            // Drop model-invented duration_minutes when no user message in the current request stated a duration/end or carried it from a draft.
            var anyDuration = earlierMinutes is not null || hasFromNow || inherited?.Arguments["duration_minutes"] is not null;
            if (!anyDuration) args.Remove("duration_minutes");
            if (!JsonNode.DeepEquals(args, call.Arguments))
                (call, note) = (call with { Arguments = args },
                    Join(note, $"start_time {givenStart:yyyy-MM-dd'T'HH:mm} → {args["start_time"]}, duration_minutes {args["duration_minutes"]} (stated by the user)"));
        }

        // 3. Duration differs from the user's message ("1 tiếng rưỡi" → 150) → take the user's value. A reservation the model sent
        //    without one gets it too: live run 28/11, "từ 8h đến 11h sáng mai" → no duration_minutes → "gửi trong bao lâu?".
        if (fromNow is null && (call.Arguments["duration_minutes"] is not null || call.Name == "prepare_reservation")
            && DurationMention.Find(context.UserMessage) is { } said
            && new ToolArguments(call.Arguments).GetInt("duration_minutes") is var given && given != said)
        {
            var args = call.Arguments.DeepClone().AsObject();
            args["duration_minutes"] = said;
            call = call with { Arguments = args };
            note = Join(note, $"duration_minutes {given} → {said} (from the user's message)");
        }

        // 3b. Day differs from the one the user named ("8 giờ sáng thứ hai tới" → the next day) → that day, keeping the model's time.
        if (fromNow is null && call.Arguments["start_time"] is not null && DayMention.Find(context.UserMessage, context.Now) is { } day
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
        // A reservation's start is grounded by step 2d, within the current request only (a part of day must not reach into a new one).
        if (fromNow is null && call.Name != "prepare_reservation" && call.Arguments["start_time"] is not null && clock is { Ambiguous: false }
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
        //     The start is the call's own (already grounded) when it has one; a reservation step 2d left without a duration gets it too.
        var startMinutes = new ToolArguments(call.Arguments).GetDateTime("start_time")?.ToVietnam() is { } callStart
            ? (int)callStart.TimeOfDay.TotalMinutes : clock is { Ambiguous: false } ? clock.Minutes : (int?)null;
        if (fromNow is null && (call.Arguments["duration_minutes"] is not null || call.Name == "prepare_reservation")
            && DurationMention.Find(context.UserMessage) is null && startMinutes is { } from
            && ClockMention.FindEnd(context.UserMessage) is { Ambiguous: false } end
            && new ToolArguments(call.Arguments).GetInt("duration_minutes") is var givenMinutes)
        {
            var minutes = end.Minutes > from ? end.Minutes - from : end.Minutes - from + 24 * 60;
            if (minutes != givenMinutes)
            {
                var args = call.Arguments.DeepClone().AsObject();
                args["duration_minutes"] = minutes;
                call = call with { Arguments = args };
                note = Join(note, $"duration_minutes {givenMinutes} → {minutes} (end time from the user's message)");
            }
        }

        // 3g. Slot design step 3: what an earlier turn settled but the history window or the model dropped. Only empty arguments are
        //     filled, only from values the user or the Backend gave (a model guess never fills itself), never for a side draft
        //     ("thêm xe … nữa" keeps its own words), and a start already past is left for BookingQuestion to ask.
        //     An explicit shift of the current draft updates both values: its offset is not a new stay length.
        if (call.Name == "prepare_reservation" && slots is { Flow: TaskFlow.Reservation, SideDraft: false })
        {
            var args = call.Arguments.DeepClone().AsObject();
            var read = new ToolArguments(args);
            var filled = new List<string>();
            if (slots.LotId is { Source: not SlotSource.Model } lotSlot
                && (read.GetInt("lot_id") is null || (read.GetInt("lot_id") != lotSlot.Value
                    && lotSlot is { Source: SlotSource.User } && lotSlot.Turn == slots.Turn && AskedLot(before) is not null)))
                (args["lot_id"], filled) = (lotSlot.Value, [.. filled, "lot_id"]);
            if (string.IsNullOrWhiteSpace(read.GetString("plate_number")) && slots.Plate is { Source: not SlotSource.Model } plateSlot)
                (args["plate_number"], filled) = (plateSlot.Value, [.. filled, "plate_number"]);
            if (fromNow is null && slots is { DraftId: not null, StartNow: false, Date.Source: not SlotSource.Model, Start.Source: not SlotSource.Model }
                && slots.DurationMinutes is not { Source: SlotSource.Model } && slots.End is not { Source: SlotSource.Model }
                && ShiftMention.Find(context.UserMessage) is { } shift
                && (shift.Kind == ShiftMention.Kind.Extend
                    ? slots.DurationMinutes?.Turn == slots.Turn || slots.End?.Turn == slots.Turn
                    : slots.Start.Turn == slots.Turn)
                && slots.StartAt is { } shiftedStart && slots.StayMinutes is { } shiftedStay)
            {
                if (read.GetDateTime("start_time") != shiftedStart)
                    (args["start_time"], filled) = ($"{shiftedStart:yyyy-MM-dd'T'HH:mm}", [.. filled, "start_time"]);
                if (read.GetInt("duration_minutes") != shiftedStay)
                    (args["duration_minutes"], filled) = (shiftedStay, [.. filled, "duration_minutes"]);
            }
            else if (read.GetDateTime("start_time") is null && !slots.StartNow && slots.Start is { Source: not SlotSource.Model }
                && slots.StartAt is { } slotStart && slotStart > context.Now)
                (args["start_time"], filled) = ($"{slotStart:yyyy-MM-dd'T'HH:mm}", [.. filled, "start_time"]);
            if (read.GetInt("duration_minutes") is null && slots.StayMinutes is { } slotStay
                && slots.DurationMinutes is not { Source: SlotSource.Model } && slots.End is not { Source: SlotSource.Model })
                (args["duration_minutes"], filled) = (slotStay, [.. filled, "duration_minutes"]);
            if (filled.Count > 0)
                (call, note) = (call with { Arguments = args }, Join(note, $"reservation args from the session slots: {string.Join(", ", filled)}"));
            if (slots.LotId is { Source: not SlotSource.Model } trustedLot) slotLot = trustedLot.Value;
        }

        // 3c. Reservation → the plate is checked against the user's registered vehicles, never against loose text: a fragment such as
        //     "51" is "seen" somewhere in any lot list (26/11: "không thấy xe" for a registered car). One car → use it, several → ask.
        var plateVerified = false;
        ToolResult? askVehicle = null;
        if (call.Name == "prepare_reservation" && context.UserId is { } userId)
        {
            var plate = new ToolArguments(call.Arguments).GetString("plate_number");
            var (vehicles, failure) = knownVehicles is not null ? (knownVehicles, null) : await VehiclesAsync(userId, ct);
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
                        $"biển số bạn nhập chưa có trong danh sách xe của bạn. Ý bạn là **{near.PlateNumber}**?",
                        $"Hỏi lại người dùng có phải xe {near.PlateNumber} không; chỉ gọi lại prepare_reservation khi họ xác nhận."),
                        $"plate '{typed}' is one character off {near.PlateNumber} → ask back");
                // Not registered: the tool says so and lists the cars they do have – never "which car?" as if they had said nothing.
                if (!PlateNumber.AreEqual(typed, plate))
                    (call, note) = (WithPlate(call, typed), Join(note, $"plate_number '{plate}' → {typed} (typed by the user, not registered)"));
            }
            else if (typed is not null && Registered(typed) is { } typedReg)
            {
                if (!PlateNumber.AreEqual(typedReg.PlateNumber, plate)) call = WithPlate(call, typedReg.PlateNumber);
                plateVerified = true;
            }
            else if (slots is { Asked: AskedSlot.Vehicle, PlateCandidates.Count: > 0 } && SlotUpdater.MentionsVehicleChoice(folded))
            {
                var offered = slots.PlateCandidates.Select(Registered).OfType<VehicleInfo>().ToList();
                return new(call, NoLots, AskWhichVehicle(offered), Join(note, "vehicle choice was not resolved → repeat the offered choices"));
            }
            else if ((changesVehicle || SlotUpdater.MentionsVehicleChoice(folded))
                     && slots is { PlateVerified: true, Plate: { Source: SlotSource.User } selected } && selected.Turn == slots.Turn
                     && Registered(selected.Value) is { } verifiedChoice)
            {
                if (!PlateNumber.AreEqual(verifiedChoice.PlateNumber, plate))
                    (call, note) = (WithPlate(call, verifiedChoice.PlateNumber), Join(note, "plate_number taken from the user's verified vehicle choice"));
                plateVerified = true;
            }
            else if (changesVehicle && slots?.Plate is { } current)
            {
                var others = vehicles.Where(v => !PlateNumber.AreEqual(v.PlateNumber, current.Value)).ToList();
                var question = others.Count > 0 ? AskWhichVehicle(others)
                    : ToolResult.Error("MISSING_FIELDS", "mình không thấy xe đã đăng ký nào khác để đổi bản nháp.");
                return new(call, NoLots, question, Join(note, "other vehicle was not uniquely selected → ask back"));
            }
            else if (NamedVehicles(context.UserMessage, vehicles) is { Count: > 0 } namedByModel)
            {
                if (namedByModel is [var only])
                {
                    if (!PlateNumber.AreEqual(only.PlateNumber, plate))
                        (call, note) = (WithPlate(call, only.PlateNumber), Join(note, $"plate_number '{plate}' → {only.PlateNumber} (named by brand/model)"));
                    plateVerified = true;
                }
                else
                {
                    if (call.Arguments["plate_number"] is not null)
                    {
                        var args = call.Arguments.DeepClone().AsObject();
                        args.Remove("plate_number");
                        call = call with { Arguments = args };
                    }
                    (askVehicle, note) = (AskWhichVehicle(namedByModel), Join(note, $"plate '{plate}': {namedByModel.Count} vehicles match brand/model → ask back"));
                }
            }
            // N-35: the car was asked and the user answered only the time or lot – a car the model picked from the list is not their choice
            else if (Registered(plate) is { } picked && vehicles.Count > 1 && OpenVehicleQuestion(history) is { } sinceAsked
                     // a car the user chose without typing its plate ("xe Vios", "xe xăng") is in the slots as their choice (review)
                     && !(slots?.Plate is { Source: >= SlotSource.User } chosenSlot && PlateNumber.AreEqual(chosenSlot.Value, picked.PlateNumber))
                     && !sinceAsked.Any(m => m.IsUserText && PlateNumber.FindIn(m.Text).Any(p => PlateNumber.AreEqual(p, picked.PlateNumber))))
            {
                var args = call.Arguments.DeepClone().AsObject();
                args.Remove("plate_number");
                (call, askVehicle, note) = (call with { Arguments = args }, AskWhichVehicle(vehicles), Join(note, $"plate '{plate}': picked by the model after the car question → ask back"));
            }
            else if (Registered(plate) is { } named)
            {
                if (!PlateNumber.AreEqual(named.PlateNumber, plate)) call = WithPlate(call, named.PlateNumber);
                plateVerified = true;
            }
            else
            {
                // The plate from an earlier message: unregistered → the tool says so (never swap in another car silently);
                // registered → that car. Else their only vehicle, else ask.
                if (LatestTyped(history) is { } earlier && Registered(earlier) is null)
                {
                    if (!AskedWhichVehicle(history))
                        return new(WithPlate(call, earlier), NoLots, Note: Join(note, $"plate_number '{plate}' → {earlier} (typed earlier, not registered)"));
                    (askVehicle, note) = (AskWhichVehicle(vehicles), Join(note, $"plate '{plate}': '{earlier}' was refused, no car picked yet → ask back"));
                }
                else
                {
                    var chosen = LatestRegisteredTyped(history, vehicles);
                    // "xe xăng á" names the car by its fuel (QA 02/12): one match → that car, several → ask only among them
                    var candidates = vehicles;
                    if (chosen is null && vehicles.Count > 1 && LatestUserValue(CurrentRequest(history), ElectricMention) is { } electric
                        && vehicles.Where(v => v.IsElectric == electric).ToList() is { Count: > 0 } sameFuel)
                        candidates = sameFuel;
                    chosen ??= candidates.Count == 1 ? candidates[0] : null;
                    if (vehicles.Count == 0)
                        return new(call, NoLots, AskWhichVehicle(vehicles), $"plate '{plate}': no registered vehicle");
                    if (chosen is null)
                        (askVehicle, note) = (AskWhichVehicle(candidates), Join(note, $"plate '{plate}': {candidates.Count} matching vehicles → ask back"));
                    else
                    {
                        call = WithPlate(call, chosen.PlateNumber);
                        note = Join(note, $"plate_number '{plate}' → {chosen.PlateNumber} (registered vehicle)");
                        plateVerified = true;
                    }
                }
            }
        }

        // 4. lot_id never looked up → the lot the user named. Including get_parking_lots: "bãi 24/24" → lot_id 2424 (eval v5, r072).
        //    A draft without any lot_id → the lot named in an earlier turn ("bãi A" in turn 1, the plate in turn 3, QA 02/12).
        var lotId = ToolGrounding.LotId(call.Arguments);
        //    A draft for a name several lots share ("bãi A": "Bãi xe nhiều tầng A", "QA Lot A") asks back even when the model picked one
        //    the lookup listed (QA 02/12, I: after "51g-12345" it drafted a full lot the user never chose).
        var unseen = lotId is { } guessed && !ToolGrounding.SeenLotIds(history).Contains(guessed) && !UserWroteLotId(context.UserMessage, guessed);
        var draft = call.Name == "prepare_reservation" && (lotId is null || !UserWroteLotId(context.UserMessage, lotId.Value));
        IReadOnlySet<int> grounded = NoLots;
        ToolResult? askLot = null;
        ParkingLotInfo? namedLot = null;
        if ((ToolGrounding.LotTools.Contains(call.Name) || call.Name == "get_parking_lots") && (unseen || draft)
            && !(slotLot is { } sl && ToolGrounding.LotId(call.Arguments) == sl))
        {
            if (await LotsAsync(ct) is not { } lots)
                return new(call, NoLots, ToolResult.Error(LotsUnavailable, "mình chưa tra được danh sách bãi lúc này. Bạn thử lại sau ít phút nhé.",
                    "Không đoán bãi; nhờ người dùng thử lại sau."), $"lot_id {lotId}: lot lookup failed", plateVerified);
            var request = CurrentRequest(history);
            // A lot named in this message wins; one that does not exist ("bãi xe ngoài trời A") is said so, never swapped for an
            // earlier turn's lot (review 03/12)
            var current = LotNameMatcher.FindMentioned(context.UserMessage, lots);
            // A loose match ("gần landmark 81" for a five-word name) only replaces a lot already settled when the lot is being asked
            // (review 03/12, S2); otherwise the earlier turns decide
            var weak = current.Count > 0 && AskedLot(before) is null && !current.Any(l => NameCoverage(context.UserMessage, l) >= 0.5);
            if (weak) current = [];
            var notFound = call.Name == "prepare_reservation" && current.Count == 0 && !weak && NamesALot(folded) ? "mình không tìm thấy bãi bạn vừa nói. " : null;
            var mentioned = current.Count > 0 || notFound is not null ? current
                : MentionedLots(call.Name == "prepare_reservation" ? (weak ? BeforeCurrentMessage(request) : request) : history, lots);
            // Still open "which of these lots": the turn that named them may have left the history window (16 messages, live 02/12 R-B)
            if (mentioned.Count == 0 && call.Name == "prepare_reservation" && OpenLotChoice(request, lots) is { Count: > 1 } open)
                mentioned = open;
            if (notFound is not null && mentioned.Count == 0)
            {
                var args = call.Arguments.DeepClone().AsObject();
                args.Remove("lot_id");   // the model's guess for a lot that does not exist
                (call, askLot, note) = (call with { Arguments = args }, ToolResult.Error("MISSING_FIELDS", $"{notFound}Bạn muốn gửi ở bãi nào (tên bãi hoặc khu vực)?",
                    "Hỏi tên bãi rồi tra get_parking_lots; không đoán lot_id."), Join(note, "the named lot does not exist → ask back"));
            }
            // Drop a guessed lot_id when no lot was mentioned so BookingQuestion asks for the lot with the rest.
            else if (call.Name == "prepare_reservation" && unseen && mentioned.Count == 0
                && !(followed is not null && ToolGrounding.LotId(followed.Arguments) == lotId)
                && !history.Any(m => m.IsUserText && UserWroteLotId(m.Text, lotId!.Value)))
            {
                var args = call.Arguments.DeepClone().AsObject();
                args.Remove("lot_id");
                (call, note) = (call with { Arguments = args }, Join(note, $"lot_id {lotId} → removed (unseen guess, no lot mentioned)"));
            }
            if (mentioned.Count == 1 && (unseen || mentioned[0].Id != lotId))
            {
                var lot = mentioned[0];
                var args = call.Arguments.DeepClone().AsObject();
                args["lot_id"] = lot.Id;
                (call, grounded, note) = (call with { Arguments = args }, new HashSet<int> { lot.Id }, Join(note, $"lot_id {lotId} → {lot.Id} ({lot.Name}, named by the user)"));
            }
            if (mentioned.Count > 1)
                (askLot, note) = (AskWhichLot(mentioned, context, notFound), Join(note, $"lot_id {lotId}: {mentioned.Count} lots share the name → ask back"));
            else
                namedLot = lots.FirstOrDefault(l => l.Id == ToolGrounding.LotId(call.Arguments));
        }

        // S1a: a lot the slots hold from the user or the Backend stays grounded after the turn that named it left the history
        if (askLot is null && slotLot is { } s && ToolGrounding.LotId(call.Arguments) == s) grounded = new HashSet<int>(grounded) { s };
        if (call.Name != "prepare_reservation")
        {
            if (askLot is not null) return new(call, NoLots, askLot, note);
            return new(call, grounded, Note: note, PlateVerified: plateVerified);
        }
        if (BookingQuestion(call, context, askLot, askVehicle, namedLot, plateVerified) is { } ask)
            return new(call, NoLots, ask, note, plateVerified);
        return new(call, grounded, Note: note, PlateVerified: plateVerified, TimesFromSlots: TimesFromSlots(call, slots));
    }

    private static (DateTimeOffset? FixedStart, (DateTimeOffset Start, int Minutes)? FromNow, bool FromNowKeptDuration) LatestEarlierStart(
        IReadOnlyList<LlmMessage> earlierTimes, string? currentMessage, DateTimeOffset now)
    {
        var userMsgs = earlierTimes.Where(m => m.IsUserText).ToList();
        for (var i = userMsgs.Count - 1; i >= 0; i--)
        {
            if (DurationMention.FindFromNow(userMsgs[i].Text, now) is { } fn)
            {
                var hasLaterDurationOrEnd = userMsgs.Skip(i + 1).Select(m => m.Text).Append(currentMessage)
                    .Any(t => DurationMention.Find(t) is not null
                              || DurationMention.FindEnd(t) is not null
                              || ClockMention.FindEnd(t) is { Ambiguous: false });
                return (null, fn, !hasLaterDurationOrEnd);
            }
            if (DurationMention.FindStart(userMsgs[i].Text, now) is { } fs)
                return (fs, null, false);
        }
        return (null, null, false);
    }

    /// <summary>The draft's start and length are exactly the ones the user stated, kept in the slots (S1: no history check needed).</summary>
    private static bool TimesFromSlots(LlmToolCall call, TaskSlots? slots)
    {
        if (slots is not { Flow: TaskFlow.Reservation, SideDraft: false, StartNow: false, Start.Source: not SlotSource.Model }
            || slots.DurationMinutes is { Source: SlotSource.Model } || slots.End is { Source: SlotSource.Model }) return false;
        var args = new ToolArguments(call.Arguments);
        return slots.StartAt is { } start && args.GetDateTime("start_time") == start
            && slots.StayMinutes is { } stay && args.GetInt("duration_minutes") == stay;
    }

    /// <summary>
    /// What a draft still lacks, asked in one message that first repeats what is already known (golden rules 2, 5, 6). QA 02/12: (F) the
    /// plate given while the lot question was open was dropped and the lot asked again in other words; (J) the car was asked first and
    /// the lot only after it. A start already past is said with a valid time to pick. Null when nothing has to be asked.
    /// </summary>
    private static ToolResult? BookingQuestion(LlmToolCall call, ToolContext context, ToolResult? askLot, ToolResult? askVehicle,
        ParkingLotInfo? lot, bool plateVerified)
    {
        var args = new ToolArguments(call.Arguments);
        var start = args.GetDateTime("start_time");
        var minutes = args.GetInt("duration_minutes");
        // Same tolerance as the Backend: "từ 5g đến 7g tối nay" asked at 21:00 is refused there too, but only after the car and lot questions
        var askTime = start is { } past && past < context.Now.AddMinutes(-10)
            ? ToolResult.Error("START_IN_PAST",
                $"giờ bắt đầu {VietnamTime.Format(past)} đã qua (bây giờ là {VietnamTime.Format(context.Now)}). Bạn muốn đặt lúc {VietnamTime.Format(past.AddDays(Math.Floor((context.Now - past).TotalDays) + 1))} hay giờ khác?",
                "Hỏi lại giờ bắt đầu; không tự chọn giờ.")
            : null;
        // No lot at all ("đặt chỗ giúp mình") is asked with the rest, not on the next turn (review r1, R1)
        askLot ??= ToolGrounding.LotId(call.Arguments) is null
            ? ToolResult.Error("MISSING_FIELDS", "bạn muốn gửi ở bãi nào (tên bãi hoặc khu vực)?", "Hỏi tên bãi rồi tra get_parking_lots; không đoán lot_id.")
            : null;
        var asks = new[] { askLot, askVehicle, askTime }.OfType<ToolResult>().ToList();
        // Ask for missing start/duration even when lot and vehicle are already known.
        if (askTime is null && (start is null || minutes is null))
            asks.Add(ToolResult.Error("MISSING_FIELDS", start is null ? "bạn muốn gửi từ mấy giờ đến mấy giờ?" : "bạn muốn gửi đến mấy giờ (hoặc trong bao lâu)?"));
        if (asks.Count == 0) return null;

        var known = new List<string>();
        if (askLot is null && lot is not null) known.Add(lot.Name);   // askLot is set whenever the lot is unknown
        if (plateVerified && args.GetString("plate_number") is { } plate) known.Add($"xe {plate}");
        if (askTime is null && start is { } from && minutes is { } m)
            known.Add($"từ {VietnamTime.Format(from)} đến {VietnamTime.Format(from.AddMinutes(m))}");
        var data = new JsonObject();
        foreach (var ask in asks)
            if (ask.Data is not null && JsonSerializer.SerializeToNode(ask.Data, ToolJson.Options) is JsonObject part)
                foreach (var (key, value) in part) data[key] = value?.DeepClone();

        var questions = string.Join(" ", asks.Select((a, i) => i == 0 && known.Count == 0 ? a.ErrorMessage : Capitalize(a.ErrorMessage!)));
        return new ToolResult
        {
            Success = false,
            ErrorCode = (askVehicle ?? asks[0]).ErrorCode,   // AskedWhichVehicle reads the car question back from this code
            ErrorMessage = known.Count > 0 ? $"mình đã ghi nhận {string.Join(", ", known)}. {questions}" : questions,
            NextStep = string.Join(" ", asks.Select(a => a.NextStep).OfType<string>()),
            Data = data.Count > 0 ? data : null
        };
    }

    internal static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpper(text[0]) + text[1..];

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

    /// <summary>
    /// Messages after the server's last "which car?" when no draft was made since; else null. Not <see cref="CurrentRequest"/>:
    /// "à khoan, bãi xe ngầm C thôi" matches CancelRegex and hid the question (live 03/12, A-CM-06).
    /// </summary>
    private static List<LlmMessage>? OpenVehicleQuestion(IReadOnlyList<LlmMessage> history)
    {
        var asked = history.ToList().FindLastIndex(m => m.ToolResult?["error_code"]?.GetValue<string>() is VehicleChoiceNeeded or "VEHICLE_NOT_OWNED");
        if (asked < 0) return null;
        var since = history.Skip(asked + 1).ToList();
        return since.Any(m => m.ToolName == "prepare_reservation" && m.ToolResult?["error_code"] is null) ? null : since;
    }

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
        Assistant.DirectionsGuard.NeedsDirections(context, turn) && await LotsAsync(ct) is { } lots
            ? Assistant.DirectionsGuard.MissingDirections(context, turn, lots)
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

    /// <summary>The lots of the latest "which lot" question of this request, while it is unanswered.</summary>
    private static IReadOnlyList<ParkingLotInfo> OpenLotChoice(IReadOnlyList<LlmMessage> request, IReadOnlyList<ParkingLotInfo> lots)
    {
        var ids = request.LastOrDefault(m => m.ToolName == "prepare_reservation")?.ToolResult?["data"]?["candidates"] is JsonArray candidates
            ? candidates.Select(c => c?["lot_id"] is JsonValue v && v.TryGetValue<int>(out var id) ? id : (int?)null).OfType<int>().ToHashSet()
            : [];
        return lots.Where(l => ids.Contains(l.Id)).ToList();
    }

    private static ToolResult AskWhichLot(IReadOnlyList<ParkingLotInfo> lots, ToolContext context, string? lead = null)
    {
        double? Distance(ParkingLotInfo l) =>
            context.Location is { } me ? GeoMath.DistanceKm(me.Latitude, me.Longitude, l.Latitude, l.Longitude) : null;

        var candidates = lots.OrderBy(l => Distance(l) ?? 0).Take(MaxCandidates).ToList();
        var list = string.Join("; ", candidates.Select(l => Distance(l) is { } km ? $"{l.Name} ({l.Address}, cách {km:0.0} km)" : $"{l.Name} ({l.Address})"));
        return new ToolResult
        {
            Success = false,
            ErrorCode = AmbiguousLot,
            ErrorMessage = lead is null ? $"có {lots.Count} bãi trùng tên bạn nói: {list}. Bạn muốn chọn bãi nào?" : $"{lead}Bạn chọn một trong các bãi: {list}?",
            NextStep = "Hỏi người dùng chọn một bãi trong danh sách, rồi dùng đúng lot_id của bãi đó.",
            Data = new { candidates = candidates.Select(l => new { lot_id = l.Id, name = l.Name, address = l.Address }) }
        };
    }
}
