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
    [GeneratedRegex(@"\b(?:dat (?:cho|truoc|bai|luon|di|giup|ho|dum|gium|ve|lich|ngay|lai|slot|vi tri|(?:o|tai) bai)|giu (?:cho|giup|ho|dum|gium|slot)|book|huy (?:cho|dat|ve|booking|lich|don))\b")]
    private static partial Regex AskedBooking();

    // "giá đặt chỗ bao nhiêu" is a price question, left to PriceQuestion and the model
    [GeneratedRegex(@"\b(?:gia|phi|bao nhieu|tien)\b")]
    private static partial Regex AskedPrice();

    [GeneratedRegex(@"\b(?:da\s+)?(?:dua|gui|nhap|go|noi|cung cap)\s+bien so\b")]
    private static partial Regex AlreadyGavePlate();

    [GeneratedRegex(@"^\s*(?:xe|bien so(?: xe)?)?\s*(?:(?:nhe|nha|a|vay)\s*)?[.!]*$")]
    private static partial Regex OnlyPlateContext();

    // Guests asking how or where to sign in need direct UI instructions instead of a generic model reply
    [GeneratedRegex(@"\b(?:(?:dang nhap|login|sign in)\s+(?:o dau|cho nao|(?:nhu )?the nao|bang cach nao|ra sao|sao|kieu gi|bang gi)|" +
                    @"(?:lam sao|cach nao|o dau|cho nao)\s+(?:de\s+)?(?:dang nhap|login|sign in)|" +
                    @"(?:cach|huong dan|link|trang|nut|cho)\s+(?:dang nhap|login|sign in)|" +
                    @"(?:muon|can|cho (?:minh|toi|tui|em))\s+(?:dang nhap|login|sign in))\b")]
    private static partial Regex AskedSignIn();

    // Viewing own bookings or sessions is an account lookup rather than a new booking request
    [GeneratedRegex(@"\b(?:(?:dat cho|lich dat|don dat(?: cho)?|booking|phien (?:do|gui)(?: xe)?|luot (?:do|gui)(?: xe)?) (?:cua (?:toi|minh|tui|em)|minh|tui|em)|" +
                    @"lich su (?:dat cho|gui xe|do xe)|(?:xem|kiem tra) (?:dat cho|lich dat|don dat|booking))\b")]
    private static partial Regex AskedViewBookings();

    [GeneratedRegex(@"\bhuy\b")]
    private static partial Regex AskedCancel();

    // Personal-account questions (vehicles, monthly pass, wallet, payments, notifications) cannot be answered for guests
    [GeneratedRegex(@"\b(?:bien so (?:xe )?(?:cua )?(?:toi|minh|tui|em)|" +
                    @"(?:xe|o to|xe may|xe dien|xe xang) (?:cua (?:toi|minh|tui|em)|(?:toi|minh|tui|em) (?:o dau|dang|bien so|la xe))|" +
                    @"(?:goi )?(?:ve|the) thang (?:cua (?:toi|minh|tui|em)|minh|tui|em|toi (?:dang|con han|het han))|" +
                    @"goi (?:thang|dang ky) cua (?:toi|minh|tui|em)|" +
                    @"so du|tien trong vi|xem vi|vi (?:dien tu )?(?:cua (?:toi|minh|tui|em)|(?:con|co) bao nhieu)|" +
                    @"lich su (?:thanh toan|giao dich)|(?:hoa don|bien lai|giao dich|thong bao|tai khoan) cua (?:toi|minh|tui|em)|thong bao chua doc)\b")]
    private static partial Regex AskedAccount();

    public const string Reply =
        "Đặt chỗ hoặc huỷ chỗ cần tài khoản, bạn đăng nhập giúp mình nhé. " +
        "Trong lúc đó mình vẫn xem được bãi còn chỗ, bảng giá và đường đi cho bạn.";

    public const string PlateFollowUpReply =
        "Bạn vẫn cần đăng nhập để mình kiểm tra xe thuộc tài khoản của bạn và tạo đặt chỗ. Biển số thôi chưa đủ để tạo đơn nhé.";

    public const string SignInReply =
        "Bạn bấm nút **Đăng nhập** trên thanh điều hướng hoặc vào trang /login để đăng nhập tài khoản SPACEIN nhé. " +
        "Sau khi đăng nhập, mình có thể xem xe, vé tháng và hỗ trợ đặt chỗ cho bạn.";

    public const string AccountReply =
        "Để xem thông tin tài khoản (xe, vé tháng, đặt chỗ hay số dư ví), bạn đăng nhập giúp mình qua nút **Đăng nhập** hoặc trang /login nhé. " +
        "Trong lúc đó mình vẫn xem được bãi còn chỗ, bảng giá và đường đi cho bạn.";

    /// <summary>The reply, or null when the user is signed in or the message does not need an account.</summary>
    public static string? Answer(string message, ToolContext context) => Answer(message, context.IsAuthenticated);

    /// <summary>The reply, or null when the user is signed in or the message does not need an account.</summary>
    public static string? Answer(string message, bool isAuthenticated, bool previousBookingHint = false)
    {
        if (isAuthenticated) return null;
        var folded = TextSearch.Fold(message);
        if (AskedSignIn().IsMatch(folded)) return SignInReply;
        if (AskedViewBookings().IsMatch(folded) && !AskedCancel().IsMatch(folded)) return AccountReply;
        if (AskedBooking().IsMatch(folded) && !AskedPrice().IsMatch(folded)) return Reply;
        if (previousBookingHint && !AskedPrice().IsMatch(folded)
            && (AlreadyGavePlate().IsMatch(folded) || (PlateNumber.FindIn(message) is [var plate]
                && OnlyPlateContext().IsMatch(TextSearch.Fold(message.Replace(plate, " ", StringComparison.Ordinal))))))
            return PlateFollowUpReply;
        return AskedAccount().IsMatch(folded) ? AccountReply : null;
    }
}
