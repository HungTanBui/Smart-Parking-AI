using System.Text.RegularExpressions;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Wallet balance, recent payments and unread notifications answered from the Backend with fixed sentences, never by the model:
/// money and payment data stay out of the prompt and the conversation history (only <see cref="HistoryNote"/> is kept).
/// </summary>
public static partial class AccountQuestion
{
    public const string HistoryNote = "(Máy chủ đã trả lời người dùng về ví, thanh toán hoặc thông báo của họ.)";
    private const int MaxPayments = 5;

    private enum Topic { Wallet, Payments, Notifications }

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

    [GeneratedRegex(@"\b(?:the nao|lam sao|cach nao|o dau)\b")]
    private static partial Regex AsksHowTo();

    public static async Task<ServerAnswer?> AnswerAsync(string message, ToolContext context, IParkingBackendClient backend, ILogger logger,
        CancellationToken ct)
    {
        var folded = TextSearch.Fold(message);
        Topic? topic = AskedWallet().IsMatch(folded) ? Topic.Wallet
            : AskedPayments().IsMatch(folded) ? Topic.Payments
            : AskedNotifications().IsMatch(folded) ? Topic.Notifications
            : null;
        if (topic is not { } asked || AsksHowTo().IsMatch(folded)) return null;

        var what = asked switch { Topic.Wallet => "số dư ví", Topic.Payments => "lịch sử thanh toán", _ => "thông báo" };
        var signIn = new ServerAnswer($"Bạn cần đăng nhập để mình xem {what} của bạn nhé.") { HistoryNote = HistoryNote };
        if (context.UserId is not { } userId) return signIn;

        try
        {
            var reply = asked switch
            {
                Topic.Wallet => $"Số dư ví của bạn hiện là **{Money.Format(await backend.GetWalletBalanceAsync(userId, ct))}**.",
                Topic.Payments => Payments(await backend.GetRecentPaymentsAsync(userId, MaxPayments, ct)),
                _ => await backend.GetUnreadNotificationCountAsync(userId, ct) is var unread and > 0
                    ? $"Bạn có **{unread}** thông báo chưa đọc, bạn xem trong mục Thông báo nhé."
                    : "Bạn không có thông báo nào chưa đọc."
            };
            return new ServerAnswer(reply) { HistoryNote = HistoryNote };
        }
        catch (UnauthorizedAccessException)   // signed in to Navi without a Backend token (demo user)
        {
            return signIn;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not read the {Topic} of user {UserId} from the Backend", asked, userId);
            return new ServerAnswer($"Mình chưa lấy được {what} của bạn, bạn thử lại sau ít phút nhé.") { HistoryNote = HistoryNote };
        }
    }

    private static string Payments(IReadOnlyList<PaymentRecord> payments) => payments.Count == 0
        ? "Bạn chưa có giao dịch thanh toán nào."
        : $"{payments.Count} giao dịch gần nhất của bạn:\n" +
          string.Join("\n", payments.Select(p => $"- {VietnamTime.Format(p.At)}: {Money.Format(p.Amount)} – {p.Status}")) +
          "\nBạn xem biên lai chi tiết trong mục Lịch sử của ứng dụng nhé.";
}
