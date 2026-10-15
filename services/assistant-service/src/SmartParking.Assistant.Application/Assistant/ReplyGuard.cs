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
}
