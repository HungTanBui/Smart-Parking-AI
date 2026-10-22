using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Last check before replying: the reply must not leak internals (tool names, snake_case parameters such as lot_id,
/// area_keyword). Eval 09/10/2026: model v3 read the error hint "…Call get_parking_lots with area_keyword…" verbatim
/// to the user. On a leak, replace it with a follow-up question based on the latest error code.
/// </summary>
public static partial class ReplyGuard
{
    [GeneratedRegex(@"\b[a-z]+(?:_[a-z]+)+\b")]
    private static partial Regex SnakeCase();

    public static bool LeaksInternals(string reply) => SnakeCase().IsMatch(reply);

    public static string SafeReply(string? lastErrorCode) => lastErrorCode switch
    {
        ToolGrounding.LotNotLookedUp or ToolCallRepair.AmbiguousLot =>
            "Mình chưa xác định được chính xác bãi bạn muốn. Bạn cho mình tên bãi (hoặc khu vực) để mình tra nhé.",
        ToolGrounding.PlateNotVerified =>
            "Bạn muốn dùng xe nào? Bạn cho mình biển số xe đã đăng ký trong tài khoản nhé.",
        _ => "Xin lỗi, mình chưa xử lý được yêu cầu này. Bạn nói rõ hơn tên bãi, thời gian hoặc biển số giúp mình nhé."
    };

    /// <summary>
    /// Every call of the round hit a feature with no Backend API → its message word for word (null otherwise).
    /// Live test 20/10/2026: the model dropped the feature name in 3 of 5 rephrasings; this also saves a model round.
    /// </summary>
    public static string? NotAvailableReply(IReadOnlyList<ToolResult> roundResults) =>
        roundResults.Count > 0 && roundResults.All(r => r.ErrorCode == ToolRegistry.NotAvailable)
            ? string.Join(" ", roundResults.Select(r => r.ErrorMessage).Distinct())
            : null;

    private static readonly Dictionary<string, string> TravelModeWords = new()
    {
        ["two_wheeler"] = "xe máy", ["walking"] = "bộ", ["transit"] = "xe buýt"
    };

    [GeneratedRegex(@"\bĐi ô tô\b", RegexOptions.IgnoreCase)]
    private static partial Regex ByCar();

    /// <summary>
    /// get_directions ran for another travel mode but the reply says "Đi ô tô…": model v6 learned that sentence from car trips only
    /// (live test 21/10/2026, a motorbike question). The figures are right, only the wording is fixed.
    /// </summary>
    public static string WithTravelMode(string reply, string travelMode) =>
        TravelModeWords.TryGetValue(travelMode, out var word) ? ByCar().Replace(reply, m => m.Value[..3] + word) : reply;

    [GeneratedRegex(@"(?:còn|đã hết|hết)\s+(?:\*\*)?(?:\d+(?:/\d+)?(?:\*\*)?\s+)?chỗ(?:\s+trống)?|còn trống(?!\s+\d)", RegexOptions.IgnoreCase)]
    private static partial Regex SpotClaim();

    /// <summary>
    /// For a turn whose lot results had no spot count (spots_note): the fine-tuned model ignores the note and still says
    /// "còn chỗ" (live test 20/10/2026), so the claim is replaced here.
    /// </summary>
    public static string WithoutSpotClaims(string reply)
    {
        var fixedReply = SpotClaim().Replace(reply, "chưa rõ số chỗ trống");
        return fixedReply == reply ? reply : fixedReply + " (Hệ thống tạm chưa lấy được số chỗ, bạn hỏi lại sau ít phút nhé.)";
    }
}
