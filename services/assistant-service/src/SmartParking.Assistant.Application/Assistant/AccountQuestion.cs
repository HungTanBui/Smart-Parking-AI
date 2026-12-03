using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Personal account data answered from the Backend with fixed sentences, without sending it to the model or history.
/// </summary>
public static partial class AccountQuestion
{
    public const string HistoryNote = "(Máy chủ đã trả lời người dùng về ví, thanh toán hoặc thông báo của họ.)";
    private const string ReservationHistoryNote = "(Máy chủ đã trả lời người dùng về các đặt chỗ gần đây của họ.)";
    private const int MaxPayments = 5;

    private enum Topic { Afford, Wallet, Payments, Notifications, Reservations }

    // "đủ trả 1 tiếng không", "có đủ tiền gửi 2 tiếng không" (QA r3 B-MY-07): balance against the fee, never a booking draft
    [GeneratedRegex(@"\bdu (?:tien )?(?:de )?(?:tra|gui|thanh toan)\b")]
    private static partial Regex AskedAfford();

    // On folded text: "so du", "tien trong vi", "vi cua toi con bao nhieu", "xem vi"
    [GeneratedRegex(@"\b(?:so du|tien trong vi|vi (?:dien tu )?(?:cua (?:toi|minh|tui|em) )?(?:con|co) bao nhieu|xem vi)\b")]
    private static partial Regex AskedWallet();

    // The user's own payments: "lich su thanh toan", "xem bien lai", "hoa don cua toi", "giao dich gan day", "da thanh toan nhung gi".
    // Not "lấy biên lai VAT thế nào" or "phải thanh toán gì khi đặt": those are how-to questions for the model.
    [GeneratedRegex(@"\b(?:lich su (?:thanh toan|giao dich)|(?:xem )?bien lai (?:cua (?:toi|minh|tui|em)|gan day)|xem bien lai|hoa don (?:cua (?:toi|minh|tui|em)|gan day)|giao dich (?:gan day|cua (?:toi|minh|tui|em))|da thanh toan (?:nhung )?gi|thanh toan gan day)\b")]
    private static partial Regex AskedPayments();

    // "thong bao chua doc", "co thong bao moi khong", "bao nhieu thong bao", "thong bao cua toi"; not "có thông báo nghỉ lễ không"
    [GeneratedRegex(@"\b(?:thong bao (?:chua doc|moi)|bao nhieu thong bao|thong bao cua (?:toi|minh|tui|em)|co thong bao (?:nao|gi) (?:khong|chua))\b")]
    private static partial Regex AskedNotifications();

    [GeneratedRegex(@"\b(?:(?:lich su|danh sach) (?:cac )?(?:dat cho|don dat(?: cho)?|booking)|(?:dat cho|don dat(?: cho)?|booking) gan day)\b")]
    private static partial Regex AskedReservationHistory();

    [GeneratedRegex(@"\b(?:the nao|lam sao|cach nao|o dau)\b")]
    private static partial Regex AsksHowTo();

    /// <param name="previousReply">The previous reply, naming the lot an affordability question means when the message does not.</param>
    public static async Task<ServerAnswer?> AnswerAsync(string message, ToolContext context, IParkingBackendClient backend, ILogger logger,
        CancellationToken ct, string? previousReply = null)
    {
        var folded = TextSearch.Fold(message);
        var minutes = DurationMention.Find(message);
        Topic? topic = minutes is not null && AskedAfford().IsMatch(folded) ? Topic.Afford
            : AskedWallet().IsMatch(folded) ? Topic.Wallet
            : AskedPayments().IsMatch(folded) ? Topic.Payments
            : AskedNotifications().IsMatch(folded) ? Topic.Notifications
            : AskedReservationHistory().IsMatch(folded) && !BookingPhrases.CancelRegex.IsMatch(folded) && !GetMyReservationsTool.ContainsBookingCode(message)
                ? Topic.Reservations
            : null;
        if (topic is not { } asked || AsksHowTo().IsMatch(folded)) return null;

        var what = asked switch
        {
            Topic.Wallet or Topic.Afford => "số dư ví",
            Topic.Payments => "lịch sử thanh toán",
            Topic.Reservations => "lịch sử đặt chỗ",
            _ => "thông báo"
        };
        var note = asked == Topic.Reservations ? ReservationHistoryNote : HistoryNote;
        var signIn = new ServerAnswer($"Bạn cần đăng nhập để mình xem {what} của bạn nhé.") { HistoryNote = note };
        if (context.UserId is not { } userId) return signIn;

        try
        {
            var reply = asked switch
            {
                Topic.Afford => await AffordAsync(message, previousReply, minutes!.Value, userId, context.Now, backend, ct),
                Topic.Wallet => $"Số dư ví của bạn hiện là **{Money.Format(await backend.GetWalletBalanceAsync(userId, ct))}**.",
                Topic.Payments => Payments(await backend.GetRecentPaymentsAsync(userId, MaxPayments, ct)),
                Topic.Reservations => Reservations(await backend.GetRecentReservationsAsync(userId, GetMyReservationsTool.RecentLimit, ct)),
                _ => await backend.GetUnreadNotificationCountAsync(userId, ct) is var unread and > 0
                    ? $"Bạn có **{unread}** thông báo chưa đọc, bạn xem trong mục Thông báo nhé."
                    : "Bạn không có thông báo nào chưa đọc."
            };
            return new ServerAnswer(reply) { HistoryNote = note };
        }
        catch (UnauthorizedAccessException)   // signed in to Navi without a Backend token (demo user)
        {
            return signIn;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not read the {Topic} of user {UserId} from the Backend", asked, userId);
            return new ServerAnswer($"Mình chưa lấy được {what} của bạn, bạn thử lại sau ít phút nhé.") { HistoryNote = note };
        }
    }

    private static async Task<string> AffordAsync(string message, string? previousReply, int minutes, string userId, DateTimeOffset now,
        IParkingBackendClient backend, CancellationToken ct)
    {
        var balance = await backend.GetWalletBalanceAsync(userId, ct);
        var lots = await backend.GetParkingLotsAsync(ct);
        var named = LotNameMatcher.FindMentioned(message, lots);
        if ((named.Count == 0 ? LotNameMatcher.FindMentioned(previousReply, lots) : named) is not [var lot])
            return $"Số dư ví của bạn hiện là **{Money.Format(balance)}**. Bạn định gửi {PriceQuestion.Stay(minutes)} ở bãi nào, mình tính phí xem có đủ không nhé.";

        var start = DurationMention.FindStart(message, now) ?? now;
        var quote = await backend.EstimateFeeAsync(lot.Id, start, minutes, isGuest: false, ct);
        if (!quote.Success)
            return $"Số dư ví của bạn hiện là **{Money.Format(balance)}**, nhưng mình chưa tính được phí ở {lot.Name}: {quote.ErrorMessage ?? "bạn thử lại sau ít phút nhé."}";
        var fee = quote.Value!.Amount;
        return $"Gửi {PriceQuestion.Stay(minutes)} ở {lot.Name} khoảng **{Money.Format(fee)}**, số dư ví của bạn là **{Money.Format(balance)}**: " +
               (balance >= fee ? "đủ để trả." : $"chưa đủ, còn thiếu **{Money.Format(fee - balance)}**. Bạn nạp thêm vào ví hoặc chọn cách thanh toán khác nhé.") +
               " Giá tạm tính theo bảng giá, chốt khi thanh toán theo giờ vào/ra thực tế.";
    }

    private static string Payments(IReadOnlyList<PaymentRecord> payments) => payments.Count == 0
        ? "Bạn chưa có giao dịch thanh toán nào."
        : $"{payments.Count} giao dịch gần nhất của bạn:\n" +
          string.Join("\n", payments.Select(p => $"- {VietnamTime.Format(p.At)}: {Money.Format(p.Amount)} – {p.Status}")) +
          "\nBạn xem biên lai chi tiết trong mục Lịch sử của ứng dụng nhé.";

    private static string Reservations(IReadOnlyList<ReservationInfo> reservations) => reservations.Count == 0
        ? "Bạn chưa có đặt chỗ nào trong lịch sử."
        : $"{reservations.Count} đặt chỗ gần đây của bạn:\n" + string.Join("\n", reservations.Select((r, index) =>
        {
            var code = GetMyReservationsTool.IsPublicBookingCode(r.Code) ? $"Mã **{r.Code}** – " : "";
            var status = r.Status switch
            {
                ReservationStatus.PendingPayment => "Chờ thanh toán",
                ReservationStatus.Confirmed => "Đã xác nhận",
                ReservationStatus.CheckedIn => "Đang gửi xe",
                ReservationStatus.Cancelled => "Đã huỷ",
                ReservationStatus.Expired => "Đã hết hạn",
                ReservationStatus.Completed => "Đã hoàn thành",
                _ => "Chưa rõ trạng thái"
            };
            return $"{index + 1}. {code}{r.LotName}, {VietnamTime.Format(r.StartTime)} – {status}.";
        }));
}
