using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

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
        new HashSet<string> { "prepare_reservation", "estimate_parking_fee", "start_navigation", "get_directions", "get_monthly_pass_quote", "prepare_monthly_pass", "compare_parking_plans" };

    /// <param name="plateVerified">The server matched the plate with the user's registered vehicles (<see cref="ToolCallRepair"/>).</param>
    /// <param name="timesFromSlots">The start and length are the ones the user stated in a turn that may have left the history (slot design S1).</param>
    public static ToolResult? Check(LlmToolCall call, IReadOnlyList<LlmMessage> history, IReadOnlySet<int>? groundedLotIds = null,
        bool plateVerified = false, bool timesFromSlots = false)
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

        // Never a reservation with a made-up time (plan 27/11): the user must have said when they arrive and for how long / until
        // when, in this or an earlier message; "3 giờ" without sáng/chiều is asked back, never guessed.
        if (call.Name == "prepare_reservation" && !timesFromSlots)
        {
            var userTexts = history.Where(m => m.IsUserText).Select(m => m.Text).ToList();
            if (!userTexts.Any(StartStated))
                return ToolResult.Error(StartTimeNotStated, "bạn muốn vào bãi lúc mấy giờ, ngày nào?",
                    "Không tự chọn giờ vào. Hỏi người dùng giờ vào (và thời lượng nếu chưa nói), rồi mới gọi prepare_reservation.");
            if (!userTexts.Any(DurationStated))
                return ToolResult.Error(DurationNotStated, "bạn định gửi xe bao lâu, hoặc ra lúc mấy giờ?",
                    "Không tự chọn thời lượng. Hỏi người dùng gửi bao lâu / ra lúc mấy giờ, rồi mới gọi prepare_reservation.");
            // The start the conversation settled on, not only this message: "3 giờ" … "ok đặt đi" must still be asked back.
            // A part of day said apart from the hours ("5g đến 7g tối nay" then "từ 5h đến 7h") settles it (QA 02/12).
            if (ClockMention.FromConversation(userTexts) is { Ambiguous: true } unclear && userTexts.All(t => DurationMention.PartOfDay(t) == ""))
                return ToolResult.Error(AmbiguousClock, $"bạn vào lúc {unclear.Minutes / 60} giờ sáng hay {unclear.Minutes / 60} giờ chiều/tối?",
                    "Không đoán sáng hay chiều. Hỏi lại người dùng, rồi mới gọi prepare_reservation.");
        }

        return null;
    }

    public const string StartTimeNotStated = "START_TIME_NOT_STATED";
    public const string DurationNotStated = "DURATION_NOT_STATED";
    public const string AmbiguousClock = "AMBIGUOUS_CLOCK";

    // "ngay bây giờ", "hiện tại": a start, though not a clock time
    private static readonly Regex NowRegex = new(@"\b(?:bay gio|ngay lap tuc|hien tai|luc nay)\b", RegexOptions.Compiled);

    // "cả ngày", "qua đêm": a stated length the tool can price, though not in minutes
    private static readonly Regex WholeStayRegex = new(@"\b(?:ca ngay|qua dem|nguyen ngay)\b", RegexOptions.Compiled);

    // DurationMention reads what ClockMention does not: "5g đến 7g", "baygio den 6h" (QA 02/12).
    private static bool StartStated(string? text) =>
        ClockMention.Find(text) is not null || NowRegex.IsMatch(TextSearch.Fold(text))
        || DurationMention.FindStart(text, VietnamTime.Now) is not null || DurationMention.FindFromNow(text, VietnamTime.Now) is not null;

    // "ra lúc 11h", "đến 11h trưa" answers "ra lúc mấy giờ?" as well as "2 tiếng" does.
    private static bool DurationStated(string? text) =>
        DurationMention.Find(text) is not null || ClockMention.FindEnd(text) is not null || WholeStayRegex.IsMatch(TextSearch.Fold(text))
        || DurationMention.FindFromNow(text, VietnamTime.Now) is not null;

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

    private static bool PlateIsKnown(string plate, IReadOnlyList<LlmMessage> history) =>
        plate.Length > 0 && history.Any(m =>
            (m.IsUserText && Normalize(m.Text!).Contains(plate, StringComparison.Ordinal))
            || (m.ToolResult is { } result && Normalize(result.ToJsonString()).Contains(plate, StringComparison.Ordinal)));

    /// <summary>"51K-123.45" → "51K12345" – matching ignores dashes, dots, spaces and case.</summary>
    private static string Normalize(string text) =>
        string.Concat(text.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
}
