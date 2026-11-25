using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// A guest asking to book or cancel gets the sign-in hint without the model.
/// Team audit 29/10/2026: "dat cho o bai B luc 8 gio sang mai trong 2 tieng" as a guest came back empty
/// ("Xin lỗi, mình chưa tạo được câu trả lời") because the booking tools are hidden from guests.
/// </summary>
public static partial class GuestBooking
{
    // Folded text; "đặt" folds like "đắt", so only booking phrases count
    [GeneratedRegex(@"\b(?:dat (?:cho|truoc|giup|ho|ve|lich)|giu (?:cho|giup)|book|huy (?:cho|dat|ve|booking))\b")]
    private static partial Regex AskedBooking();

    // "giá đặt chỗ bao nhiêu" is a price question, left to PriceQuestion and the model
    [GeneratedRegex(@"\b(?:gia|phi|bao nhieu|tien)\b")]
    private static partial Regex AskedPrice();

    public const string Reply =
        "Đặt chỗ hoặc huỷ chỗ cần tài khoản, bạn đăng nhập giúp mình nhé. " +
        "Trong lúc đó mình vẫn xem được bãi còn chỗ, bảng giá và đường đi cho bạn.";

    /// <summary>The reply, or null when the user is signed in or the message is not a booking request.</summary>
    public static string? Answer(string message, ToolContext context)
    {
        if (context.IsAuthenticated) return null;
        var folded = TextSearch.Fold(message);
        return AskedBooking().IsMatch(folded) && !AskedPrice().IsMatch(folded) ? Reply : null;
    }
}
