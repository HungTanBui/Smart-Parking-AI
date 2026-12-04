using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Infrastructure.Backend.Http;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Wallet, payments, unread notifications (Sprint 4): fixed sentences from Backend data, and card data kept out of the chat.</summary>
public class AccountQuestionTests
{
    private static readonly MockParkingBackendClient Mock =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static ToolContext Context(string? userId) => new()
    {
        ConversationId = "c1", UserId = userId, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
    };

    private static Task<ServerAnswer?> Ask(string message, string? userId = "user001", IParkingBackendClient? backend = null) =>
        AccountQuestion.AnswerAsync(message, Context(userId), backend ?? Mock, NullLogger.Instance, CancellationToken.None);

    [Theory]
    [InlineData("số dư ví của tôi còn bao nhiêu?")]
    [InlineData("so du vi")]
    [InlineData("ví của mình còn bao nhiêu tiền")]
    public async Task The_wallet_balance_is_answered_from_the_backend(string message)
    {
        // Act
        var answer = await Ask(message);

        // Assert
        Assert.Equal("Số dư ví của bạn hiện là **150.000đ**.", answer!.Reply);
        Assert.Equal(AccountQuestion.HistoryNote, answer.HistoryNote);   // the amount never goes into the history
    }

    [Theory]
    [InlineData("lịch sử thanh toán của tôi")]
    [InlineData("cho mình xem biên lai")]
    [InlineData("giao dich gan day")]
    public async Task Recent_payments_are_listed_with_date_amount_and_status_only(string message)
    {
        // Act
        var answer = await Ask(message);

        // Assert
        Assert.Matches(@"^\d giao dịch gần nhất của bạn:\n- \d\d:\d\d \d\d/\d\d/\d{4}: [\d.]+đ – thành công", answer!.Reply);
        Assert.True(answer.Reply.Split('\n').Count(l => l.StartsWith("- ")) <= 5);
        Assert.Equal(AccountQuestion.HistoryNote, answer.HistoryNote);
    }

    [Theory]
    [InlineData("tôi có thông báo mới không")]
    [InlineData("bao nhieu thong bao chua doc")]
    public async Task Unread_notifications_are_counted_without_their_content(string message) =>
        Assert.Equal("Bạn có **2** thông báo chưa đọc, bạn xem trong mục Thông báo nhé.", (await Ask(message))!.Reply);

    // QA r3 B-MY-07: "đủ trả 1 tiếng không" is balance against the fee, answered here instead of a booking draft
    [Theory]
    [InlineData("vậy đủ trả 1 tiếng ở bãi xe Alpha không?", null, 30_000, "chưa đủ, còn thiếu **10.000đ**")]
    [InlineData("có đủ tiền gửi 2 tiếng không", "Gửi xe 3 tiếng ở Bãi xe Alpha khoảng **40.000đ**.", 15_000, "đủ để trả.")]
    [InlineData("có đủ tiền gửi 2 tiếng không", null, 15_000, "Bạn định gửi 2 tiếng ở bãi nào")]
    public async Task Affordability_compares_the_balance_with_the_estimated_fee(string message, string? previousReply, int fee, string expected)
    {
        var alpha = new ParkingLotInfo(1, "lot-1", "Bãi xe Alpha", "1 Đường X", 10.77, 106.70, 50, 20, 20_000, 50_000, "24/7", true, false, false, false);
        var backend = StubBackend.Over(Mock,
            (nameof(IParkingBackendClient.GetWalletBalanceAsync), _ => Task.FromResult(20_000m)),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([alpha])),
            (nameof(IParkingBackendClient.EstimateFeeAsync), args =>
                Task.FromResult(BackendResult<FeeQuote>.Ok(new FeeQuote(1, alpha.Name, (int)args![2]!, fee, [])))));

        var answer = await AccountQuestion.AnswerAsync(message, Context("user001"), backend, NullLogger.Instance, CancellationToken.None, previousReply);

        Assert.Contains(expected, answer!.Reply);
        Assert.Contains("20.000đ", answer.Reply);
        Assert.Equal(AccountQuestion.HistoryNote, answer.HistoryNote);
    }

    [Fact]
    public async Task A_guest_is_asked_to_sign_in() =>
        Assert.Equal("Bạn cần đăng nhập để mình xem số dư ví của bạn nhé.", (await Ask("số dư ví", userId: null))!.Reply);

    private sealed class Token : IUserAccessToken
    {
        public string? Current => "jwt-abc";
    }

    private sealed class Failing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("", Encoding.UTF8, "application/json") });
    }

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Failing()) { BaseAddress = new Uri("http://gateway.test/") };
    }

    [Fact]
    public async Task A_navi_user_without_a_backend_token_is_asked_to_sign_in()
    {
        // Arrange
        var backend = new HybridParkingBackendClient(new Factory(), new NoToken(), NullLogger<HybridParkingBackendClient>.Instance);

        // Act + Assert
        Assert.Equal("Bạn cần đăng nhập để mình xem số dư ví của bạn nhé.", (await Ask("số dư ví", backend: backend))!.Reply);
    }

    private sealed class NoToken : IUserAccessToken
    {
        public string? Current => null;
    }

    [Theory]
    [InlineData("số dư ví", "Mình chưa lấy được số dư ví của bạn, bạn thử lại sau ít phút nhé.")]
    [InlineData("lịch sử thanh toán", "Mình chưa lấy được lịch sử thanh toán của bạn, bạn thử lại sau ít phút nhé.")]
    [InlineData("có thông báo mới không", "Mình chưa lấy được thông báo của bạn, bạn thử lại sau ít phút nhé.")]
    public async Task A_backend_failure_says_try_again_later(string message, string expected)
    {
        // Arrange
        var backend = new HybridParkingBackendClient(new Factory(), new Token(), NullLogger<HybridParkingBackendClient>.Instance);

        // Act + Assert
        Assert.Equal(expected, (await Ask(message, backend: backend))!.Reply);
    }

    [Theory]
    [InlineData("vì tôi đến muộn nên muốn đổi giờ")]
    [InlineData("bãi Nguyễn Huệ giá bao nhiêu")]
    [InlineData("thông báo cho mình khi bãi còn chỗ")]
    [InlineData("có thông báo nghỉ lễ không")]
    [InlineData("phải thanh toán gì khi đặt chỗ")]
    [InlineData("lấy biên lai VAT thế nào")]
    public async Task Other_questions_are_left_alone(string message) => Assert.Null(await Ask(message));

    [Theory]
    [InlineData("thẻ của mình là 4111 1111 1111 1111")]
    [InlineData("4111-1111-1111-1111 hết hạn 12/28")]
    [InlineData("5500005555555559")]
    [InlineData("mã CVV là 123")]
    [InlineData("cvc 456")]
    public void A_card_number_or_cvv_is_caught(string message) => Assert.True(PaymentCardGuard.LooksLikeCard(message));

    [Theory]
    [InlineData("biển số 51K-123.45, sđt 0901234567")]
    [InlineData("4111 1111 1111 1112")]   // fails the Luhn check
    [InlineData("đặt chỗ ngày 2026-11-12 lúc 08:00")]
    [InlineData("12345678901234567890123")]   // longer than any card
    [InlineData("huỷ giúp mình đặt chỗ RES-20261104-000009")]   // a booking code that passes Luhn
    [InlineData("gọi mình số 0901234567 hoặc +84901234567")]
    [InlineData("xe 51A-123.45 đang ở đâu")]
    public void Plates_phones_dates_and_non_card_numbers_are_not_caught(string message) => Assert.False(PaymentCardGuard.LooksLikeCard(message));

    [Fact]
    public void The_payment_button_carries_the_booking_code_and_never_a_url()
    {
        // Arrange
        var reservation = new ReservationInfo(3, "51K-123.45", 1, "Bãi A", "A01", DateTimeOffset.Now, DateTimeOffset.Now.AddHours(2),
            DateTimeOffset.Now.AddMinutes(15), ReservationStatus.PendingPayment, false, 40_000) { Code = "RES-20261111-000003" };

        // Act
        var action = AssistantAction.OpenPayment(reservation);

        // Assert
        Assert.Equal(("open_payment", "Thanh toán", null, 1, "RES-20261111-000003"), (action.Type, action.Label, action.Url, action.LotId, action.Detail));
        Assert.Equal("3", AssistantAction.OpenPayment(reservation with { Code = null }).Detail);   // the mock has no booking code
    }

    [Theory]
    [InlineData("tôi muốn huỷ vé")]
    [InlineData("tôi muốn huỷ yêu cầu đặt trước đó")]
    public async Task Confirmed_booking_cancellation_guides_to_booking_history_with_action(string message)
    {
        var answer = await Ask(message, backend: Mock);

        Assert.NotNull(answer);
        Assert.Contains("đã được đặt", answer!.Reply);
        Assert.Contains("Lịch sử đặt chỗ", answer.Reply);
        Assert.NotNull(answer.Action);
        Assert.Equal("open_bookings", answer.Action!.Type);
    }

    [Theory]
    [InlineData("huỷ vé tháng")]
    [InlineData("huỷ đặt chỗ có được hoàn tiền không?")]
    public async Task Monthly_pass_and_cancellation_policy_questions_are_not_intercepted(string message) =>
        Assert.Null(await Ask(message, backend: Mock));

    [Fact]
    public async Task Unpaid_pending_hold_keeps_in_chat_cancellation_draft_flow()
    {
        var now = DateTimeOffset.Now;
        var backend = StubBackend.Over(Mock,
            (nameof(IParkingBackendClient.GetRecentReservationsAsync), _ => Task.FromResult<IReadOnlyList<ReservationInfo>>(
            [
                new(7, "51K-123.45", 1, "Bãi A", "A01", now.AddHours(1), now.AddHours(3), now.AddMinutes(10), ReservationStatus.PendingPayment, false, 40_000)
                { Code = "RES-PENDING-7" }
            ])));

        Assert.Null(await Ask("tôi muốn huỷ vé", backend: backend));
    }
}
