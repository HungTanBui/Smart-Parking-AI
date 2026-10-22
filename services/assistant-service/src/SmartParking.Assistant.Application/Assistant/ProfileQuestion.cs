using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// "Tên tôi là gì?", "tôi là ai?", "SĐT / email của tôi?" answered from the Identity profile without the model.
/// Live test 20/10/2026: model v6 had the profile in its context and still answered "Mình là trợ lý AI…".
/// </summary>
public static partial class ProfileQuestion
{
    // On folded text (no diacritics, lower case): "ten cua toi la gi", "toi ten gi", "ban biet toi la ai", "sdt cua minh"
    [GeneratedRegex(@"\b(?:ten (?:cua )?(?:toi|minh|tui|em)|(?:toi|minh|tui|em) ten (?:la )?gi|(?:toi|minh|tui) la ai|" +
                    @"(?:so dien thoai|sdt|email) (?:cua )?(?:toi|minh|tui|em))\b")]
    private static partial Regex Asked();

    /// <summary>The reply, or null when the message does not ask about the user's own profile.</summary>
    public static string? Answer(string message, ToolContext context)
    {
        if (!Asked().IsMatch(TextSearch.Fold(message))) return null;
        if (!context.IsAuthenticated)
            return "Bạn chưa đăng nhập nên mình chưa biết bạn là ai. Bạn đăng nhập để mình xem được thông tin tài khoản nhé.";
        if (context.Profile is not { } p || string.IsNullOrWhiteSpace(p.FullName))
            return "Mình chưa lấy được hồ sơ của bạn từ hệ thống, bạn thử hỏi lại sau ít phút nhé.";

        var phone = string.IsNullOrWhiteSpace(p.PhoneNumber) ? "chưa cập nhật số điện thoại" : $"số điện thoại {p.PhoneNumber}";
        return $"Theo hồ sơ tài khoản, bạn là **{p.FullName.Trim()}** ({phone}, email {p.MaskedEmail}).";
    }
}
