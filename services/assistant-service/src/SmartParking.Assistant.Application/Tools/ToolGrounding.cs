using System.Text.Json.Nodes;

namespace SmartParking.Assistant.Application.Tools;

/// <summary>
/// Blocks parameters the model GUESSED before calling tools with consequences (reservation, fees, navigation).
/// v3 evaluation (06/10/2026): 4/5 misses were the model calling prepare_reservation straight away with a made-up lot_id/plate – once it hit
/// a lot that REALLY exists, so the Backend raised no error and the draft had the wrong lot. These rules apply to every LLM (self-hosted or cloud):
/// - lot_id must have appeared in a tool result of the conversation (lot search, name lookup, my reservations...)
///   or be derived by the server from the user's own message (<see cref="ToolCallRepair"/>);
/// - the plate of a reservation must appear in a tool result (get_my_vehicles...) or have been said by the user.
/// Violation → an error with a user-readable message (model v3 reads the message verbatim) and a next_step for the model to self-correct.
/// </summary>
public static class ToolGrounding
{
    public const string LotNotLookedUp = "LOT_NOT_LOOKED_UP";
    public const string PlateNotVerified = "PLATE_NOT_VERIFIED";

    public static readonly IReadOnlySet<string> LotTools =
        new HashSet<string> { "prepare_reservation", "estimate_parking_fee", "start_navigation", "get_directions" };

    /// <param name="plateVerified">The server matched the plate with the user's registered vehicles (<see cref="ToolCallRepair"/>).</param>
    public static ToolResult? Check(LlmToolCall call, IReadOnlyList<LlmMessage> history, IReadOnlySet<int>? groundedLotIds = null,
        bool plateVerified = false)
    {
        if (LotTools.Contains(call.Name) && LotId(call.Arguments) is { } lotId
            && groundedLotIds?.Contains(lotId) != true && !SeenLotIds(history).Contains(lotId))
            return ToolResult.Error(LotNotLookedUp,
                "mình chưa xác định được chính xác bãi bạn muốn. Bạn cho mình tên bãi (hoặc khu vực) để mình tra nhé.",
                $"Bãi #{lotId} chưa có trong kết quả tra cứu – không tự đoán lot_id. Gọi get_parking_lots với " +
                           "area_keyword là tên bãi người dùng nói (hoặc search_nearby_parking_lots), rồi dùng đúng lot_id trong kết quả.");

        if (call.Name == "prepare_reservation" && !plateVerified
            && new ToolArguments(call.Arguments).GetString("plate_number") is { } plate
            && !PlateIsKnown(Normalize(plate), history))
            // The plate is usually one the model made up: echoing it reads like another user's car, so the message stays generic.
            return ToolResult.Error(PlateNotVerified,
                "mình chưa thấy biển số này trong danh sách xe của bạn. Bạn chọn giúp mình một xe đã đăng ký hoặc cho mình biển số xe nhé.",
                "Không tự đoán biển số và không nhắc lại biển số vừa đoán. Gọi get_my_vehicles để lấy biển số; " +
                "nếu người dùng có nhiều xe mà chưa nói rõ xe nào thì hỏi lại họ.");

        return null;
    }

    public static int? LotId(JsonObject args) => new ToolArguments(args).GetInt("lot_id");

    public static HashSet<int> SeenLotIds(IReadOnlyList<LlmMessage> history)
    {
        var ids = new HashSet<int>();
        foreach (var message in history)
            if (message.ToolResult is { } result) CollectLotIds(result, ids);
        return ids;
    }

    private static void CollectLotIds(JsonNode? node, HashSet<int> ids)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (key == "lot_id" && value is JsonValue v && v.TryGetValue<int>(out var id)) ids.Add(id);
                    else CollectLotIds(value, ids);
                }
                break;
            case JsonArray array:
                foreach (var item in array) CollectLotIds(item, ids);
                break;
        }
    }

    /// <summary>The plate was said by the user or returned by a tool earlier in the conversation.</summary>
    public static bool PlateSeen(string plate, IReadOnlyList<LlmMessage> history) => PlateIsKnown(Normalize(plate), history);

    private static bool PlateIsKnown(string plate, IReadOnlyList<LlmMessage> history) =>
        plate.Length > 0 && history.Any(m =>
            (m.IsUserText && Normalize(m.Text!).Contains(plate, StringComparison.Ordinal))
            || (m.ToolResult is { } result && Normalize(result.ToJsonString()).Contains(plate, StringComparison.Ordinal)));

    /// <summary>"51K-123.45" → "51K12345" – matching ignores dashes, dots, spaces and case.</summary>
    private static string Normalize(string text) =>
        string.Concat(text.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
}
