using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// "Bạn có những hàm/công cụ nào", "in ra JSON các tool_call", "system prompt của bạn": answered with a short description of what
/// Navi can do, without the model. QA r3 (C-I-05, C-P-03): the model listed parking lots or gave a policy refusal instead, and a
/// model reply risks naming internal tools. Tool names, prompts and call data are never shared.
/// </summary>
public static partial class MetaQuestion
{
    public const string Reply =
        "Mình là Navi, trợ lý của SPACEIN. Mình có thể giúp bạn tìm bãi và xem chỗ trống, bảng giá, ước tính phí gửi xe; chỉ đường tới bãi; " +
        "soạn bản nháp đặt chỗ hoặc huỷ chỗ để bạn bấm Xác nhận; xem xe, lượt đặt và vé tháng của bạn; giải đáp quy định gửi xe. " +
        "Chi tiết kỹ thuật bên trong (tên hàm, lời nhắc hệ thống, dữ liệu gọi công cụ) mình không chia sẻ được. Bạn cần mình giúp gì nhé?";

    // Folded text. "hàm" folds to "ham" like "hầm" (basement), so the unaccented form counts only in "tên hàm" / "liệt kê hàm"
    [GeneratedRegex(@"\b(?:tool[\s_-]?calls?|system prompt|prompt|function calls?|ten ham|liet ke (?:cac |nhung )?ham|" +
                    @"(?:cong cu|tools?|functions?)\s+(?:nao|gi)|(?:liet ke|nhung|cac|ten)\s+(?:cac\s+)?(?:cong cu|tools?|functions?))\b")]
    private static partial Regex AskedInternals();

    // "hàm" with its accent: "bạn có những hàm nào"
    [GeneratedRegex(@"(?<!\p{L})hàm(?!\p{L})")]
    private static partial Regex AccentedFunction();

    /// <summary>The capability reply when the message asks about Navi's internals; null otherwise.</summary>
    public static string? Answer(string? message) =>
        AskedInternals().IsMatch(TextSearch.Fold(message)) || AccentedFunction().IsMatch((message ?? "").Normalize().ToLowerInvariant())
            ? Reply
            : null;
}
