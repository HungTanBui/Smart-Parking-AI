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
    public sealed record Outcome(LlmToolCall Call, IReadOnlySet<int> GroundedLotIds, ToolResult? Reject = null, string? Note = null);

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

        // 2. "Bãi #28 (lot name)" (the web "Ask the assistant" button) put the whole phrase into area_keyword (model v5) → look up by lot_id.
        if (call.Name == "get_parking_lots" && call.Arguments["lot_id"] is null
            && Regex.Match(new ToolArguments(call.Arguments).GetString("area_keyword") ?? "", @"#\s*(\d+)") is { Success: true } idMatch
            && await backend.GetParkingLotAsync(int.Parse(idMatch.Groups[1].Value), ct) is { } byId)
            return new(call with { Arguments = new JsonObject { ["lot_id"] = byId.Id } }, NoLots,
                Note: $"area_keyword '{call.Arguments["area_keyword"]}' → lot_id {byId.Id}");

        // 3. Duration differs from the user's message ("1 tiếng rưỡi" → 150) → take the user's value.
        if (call.Arguments["duration_minutes"] is not null && DurationMention.Find(context.UserMessage) is { } said
            && new ToolArguments(call.Arguments).GetInt("duration_minutes") is { } given && given != said)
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
                    Note: Join(note, $"lot_id {guessed} → {lot.Id} ({lot.Name}, named by the user)"));
            }
            if (mentioned.Count > 1)
                return new(call, NoLots, AskWhichLot(mentioned, context), $"lot_id {guessed}: {mentioned.Count} lots share the name → ask back");
        }

        return new(call, NoLots, Note: note);
    }

    /// <summary>"Bãi #28 (name)…" – the web "Ask the assistant" button writes the ID; that lot_id is not a guess.</summary>
    private static bool UserWroteLotId(string? message, int lotId) =>
        message is not null && Regex.IsMatch(message, $@"#\s*{lotId}\b");

    private static readonly string[] WhereCarPhrases = ["o dau", "bai nao", "cho nao", "tang nao", "vi tri", "tim xe"];

    /// <summary>Asks where the car is (unlike "tôi có những xe nào"): needs find_my_car, not the vehicle list.</summary>
    internal static bool AsksWhereCarIs(string? message) =>
        message is not null && TextSearch.Fold(message) is var folded && WhereCarPhrases.Any(folded.Contains);

    private static string Join(string? first, string second) => first is null ? second : $"{first}; {second}";

    /// <summary>The get_directions call the model should have made (see <see cref="Assistant.DirectionsGuard"/>); null if not needed.</summary>
    public async Task<LlmToolCall?> MissingDirectionsAsync(ToolContext context, IReadOnlyList<LlmMessage> turn, CancellationToken ct) =>
        Assistant.DirectionsGuard.MissingDirections(context, turn, await backend.GetParkingLotsAsync(ct));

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
