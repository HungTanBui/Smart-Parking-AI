using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

public class PriceQuestionTests
{
    private static readonly DateTimeOffset Morning = new(2026, 11, 20, 9, 0, 0, TimeSpan.FromHours(7));

    private static MockParkingBackendClient NewMock() =>
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static ParkingLotInfo Lot(int id, string name, string? priceNote = null, string? overnightNote = null) =>
        new(id, $"lot-{id}", name, "1 Đường X", 10.77, 106.70, 50, 20, 20_000, 50_000, "24/7", true, false, false, false)
        {
            PriceNote = priceNote,
            OvernightNote = overnightNote
        };

    private static IParkingBackendClient WithLots(IReadOnlyList<ParkingLotInfo> lots, Func<int, BackendResult<FeeQuote>>? estimate = null) =>
        StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult(lots)),
            (nameof(IParkingBackendClient.EstimateFeeAsync), args =>
                Task.FromResult(estimate?.Invoke((int)args![0]!) ?? BackendResult<FeeQuote>.Fail("NO_TARIFF", "Chưa có bảng giá"))));

    [Fact]
    public async Task Returns_null_when_no_lots_or_ambiguous_lot_and_caps_a_long_comparison()
    {
        Assert.Null(await PriceQuestion.AnswerAsync("bảng giá", null, WithLots([]), Morning, CancellationToken.None));

        // Too many lots: compared on the 5 open lots with the most free spots instead of a hand-off to the model (live test 02/12)
        var tooMany = Enumerable.Range(1, 6).Select(i => Lot(i, $"Bãi {i}", "20.000đ/giờ")).ToList();
        var compared = await PriceQuestion.AnswerAsync("so sánh giá các bãi", null, WithLots(tooMany), Morning, CancellationToken.None);
        Assert.EndsWith("Đây là 5 bãi đang mở còn nhiều chỗ nhất; bạn nhắn tên bãi khác để xem giá bãi đó nhé.", compared!.Reply);

        var duplicate = new[] { Lot(1, "Bãi xe 24/24 A", "20.000đ"), Lot(2, "Bãi xe 24/24 B", "25.000đ") };
        Assert.Null(await PriceQuestion.AnswerAsync("giá bãi 24/24", null, WithLots(duplicate), Morning, CancellationToken.None));
    }

    [Fact]
    public async Task Single_lot_without_tariff_or_without_overnight_note_formats_cleanly()
    {
        var nullPrice = Lot(1, "Bãi xe Alpha", priceNote: null);
        var noOvernight = Lot(2, "Bãi xe Beta", priceNote: "15.000đ/giờ", overnightNote: null);
        var backend = WithLots([nullPrice, noOvernight]);

        var unpriced = await PriceQuestion.AnswerAsync("bảng giá Bãi xe Alpha", null, backend, Morning, CancellationToken.None);
        Assert.Contains("chưa có bảng giá trên hệ thống", unpriced!.Reply);

        var tariff = await PriceQuestion.AnswerAsync("bảng giá Bãi xe Beta", null, backend, Morning, CancellationToken.None);
        Assert.StartsWith("Bảng giá Bãi xe Beta: 15.000đ/giờ.", tariff!.Reply);
        Assert.DoesNotContain("Ngoài ra,", tariff.Reply);
    }

    [Fact]
    public async Task Single_lot_fee_failure_uses_backend_error_or_generic_fallback()
    {
        var lot = Lot(1, "Bãi xe Alpha", priceNote: "20.000đ/giờ");
        var customError = WithLots([lot], _ => BackendResult<FeeQuote>.Fail("CUSTOM", "Không tính được lúc này."));
        var nullError = WithLots([lot], _ => new BackendResult<FeeQuote>(false, null, "ERR", null));

        var res1 = await PriceQuestion.AnswerAsync("gửi 2 tiếng ở Bãi xe Alpha bao nhiêu tiền", null, customError, Morning, CancellationToken.None);
        var res2 = await PriceQuestion.AnswerAsync("gửi 2 tiếng ở Bãi xe Alpha bao nhiêu tiền", null, nullError, Morning, CancellationToken.None);

        Assert.Equal("Không tính được lúc này.", res1!.Reply);
        Assert.Equal("Mình chưa tính được phí lúc này, bạn thử lại sau ít phút nhé.", res2!.Reply);
    }

    [Fact]
    public async Task All_tariffs_handles_no_priced_lots_and_identical_tariffs_and_different_tariffs()
    {
        var nonePriced = await PriceQuestion.AnswerAsync("bảng giá", null, WithLots([Lot(1, "Bãi A"), Lot(2, "Bãi B")]), Morning, CancellationToken.None);
        Assert.Equal("Các bãi trên hệ thống chưa có bảng giá nên mình chưa báo giá được.", nonePriced!.Reply);

        var sameLots = new[]
        {
            Lot(1, "Bãi A", "20.000đ/giờ", "+50.000đ qua đêm"),
            Lot(2, "Bãi B", "20.000đ/giờ", "+50.000đ qua đêm"),
            Lot(3, "Bãi C", "chưa có bảng giá")
        };
        var same = await PriceQuestion.AnswerAsync("bảng giá", null, WithLots(sameLots), Morning, CancellationToken.None);
        Assert.StartsWith("Bãi A và Bãi B đang cùng bảng giá: 20.000đ/giờ. Ngoài ra, +50.000đ qua đêm.", same!.Reply);
        Assert.Contains("Bãi C chưa có bảng giá.", same.Reply);

        var diffLots = new[]
        {
            Lot(1, "Bãi A", "20.000đ/giờ", null),
            Lot(2, "Bãi B", "30.000đ/giờ", "+40.000đ qua đêm")
        };
        var diff = await PriceQuestion.AnswerAsync("bảng giá", null, WithLots(diffLots), Morning, CancellationToken.None);
        Assert.Contains("- **Bãi A**: 20.000đ/giờ", diff!.Reply);
        Assert.Contains("- **Bãi B**: 30.000đ/giờ; +40.000đ qua đêm", diff.Reply);
    }

    [Fact]
    public async Task Compare_handles_no_priced_cheapest_and_equal_prices()
    {
        var none = await PriceQuestion.AnswerAsync("so sánh giá", null, WithLots([Lot(1, "Bãi A")]), Morning, CancellationToken.None);
        Assert.Equal("Các bãi trên hệ thống chưa có bảng giá nên mình chưa so sánh được.", none!.Reply);

        var diffBackend = WithLots([Lot(1, "Bãi Đắt", "30.000đ"), Lot(2, "Bãi Rẻ", "10.000đ")],
            id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, $"Bãi {id}", 120, id == 1 ? 60_000 : 20_000, [])));
        var diff = await PriceQuestion.AnswerAsync("so sánh giá", null, diffBackend, Morning, CancellationToken.None);
        Assert.Contains("- **Bãi Rẻ**: 20.000đ\n- **Bãi Đắt**: 60.000đ", diff!.Reply);
        Assert.Contains("Rẻ nhất là **Bãi Rẻ**.", diff.Reply);

        var equalBackend = WithLots([Lot(1, "Bãi A", "20.000đ"), Lot(2, "Bãi B", "20.000đ")],
            id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, $"Bãi {id}", 120, 40_000, [])));
        var equal = await PriceQuestion.AnswerAsync("so sánh giá", null, equalBackend, Morning, CancellationToken.None);
        Assert.Contains("Các bãi đang cùng mức giá, bạn chọn bãi tiện đường nhất là được nhé!", equal!.Reply);
    }

    [Theory]
    [InlineData("so sánh giá từ 10h ngày mai", "10:00 21/11")]
    [InlineData("gửi 2 tiếng từ 10h ngày mai bao nhiêu tiền", "10:00 21/11")]
    [InlineData("so sánh giá từ 10h hôm nay", "10:00")]
    public async Task Comparison_shows_date_when_stated_start_is_on_another_day(string message, string expectedStart)
    {
        var backend = WithLots([Lot(1, "Bãi A", "20.000đ")],
            id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, "Bãi A", 120, 40_000, [])));

        var answer = await PriceQuestion.AnswerAsync(message, null, backend, Morning, CancellationToken.None);

        Assert.Contains($"tính từ {expectedStart}, đã gồm phí qua đêm", answer!.Reply);
    }

    [Theory]
    [InlineData(45, "45 phút")]
    [InlineData(60, "1 tiếng")]
    [InlineData(90, "1 tiếng 30 phút")]
    [InlineData(180, "3 tiếng")]
    public void Stay_formats_minutes_and_hours(int minutes, string expected) =>
        Assert.Equal(expected, PriceQuestion.Stay(minutes));

    [Theory]
    [InlineData("giữ chỗ 2 tiếng ở bãi Tao Đàn")]
    [InlineData("book bãi Tao Đàn 2 tiếng")]
    [InlineData("huỷ đặt chỗ 2 tiếng")]
    [InlineData("hoá đơn gửi xe của mình")]
    [InlineData("xe đang gửi bao nhiêu tiền")]
    public async Task Booking_and_own_stay_messages_return_null(string message) =>
        Assert.Null(await PriceQuestion.AnswerAsync(message, null, NewMock(), Morning, CancellationToken.None));

    [Theory]
    [InlineData("đặt bãi đó 14h đến 16h chiều mai xe 51K-999.88")]
    [InlineData("vậy đặt bãi đó 10h đến 12h sáng mai")]
    [InlineData("cho mình hỏi giá gửi xe bãi nhiều tầng A, còn chỗ không, nếu còn thì đặt luôn tối mai 19h-21h xe 51K-111.11, à với lại ví mình còn bao nhiêu")]
    [InlineData("bãi đó 14h đến 16h chiều mai")]
    [InlineData("giá bãi nhiều tầng A bao nhiêu, đặt luôn 19h-21h tối mai")]
    public async Task Booking_and_combined_price_booking_messages_return_null(string message)
    {
        var lotA = Lot(1, "Bãi xe nhiều tầng A", "20.000đ/giờ");
        var backend = WithLots([lotA], id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, lotA.Name, 120, 40_000, ["40.000đ"])));
        const string previousReply = "Bảng giá Bãi xe nhiều tầng A: 20.000đ/giờ.";

        Assert.Null(await PriceQuestion.AnswerAsync(message, previousReply, backend, Morning, CancellationToken.None));
    }

    [Theory]
    [InlineData("bãi nào đắt nhất")]
    [InlineData("gửi 2 tiếng ở Bãi xe Alpha")]
    [InlineData("đỗ 2 tiếng ở Bãi xe Alpha")]
    public async Task Price_comparisons_and_stay_estimates_still_answer(string message)
    {
        var alpha = Lot(1, "Bãi xe Alpha", "20.000đ/giờ");
        var beta = Lot(2, "Bãi xe Beta", "30.000đ/giờ");
        var backend = WithLots([alpha, beta], id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, $"Bãi {id}", 120, id == 1 ? 40_000 : 60_000, ["40.000đ"])));

        Assert.NotNull(await PriceQuestion.AnswerAsync(message, null, backend, Morning, CancellationToken.None));
    }

    [Fact]
    public async Task Follow_up_naming_another_lot_keeps_the_price_topic()
    {
        var lotA = Lot(1, "Bãi xe nhiều tầng A", "20.000đ/giờ");
        var lotC = Lot(3, "Bãi xe ngầm C", "25.000đ/giờ");
        var backend = WithLots([lotA, lotC], id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, $"Bãi {id}", 120, id == 1 ? 40_000 : 50_000, ["50.000đ"])));

        var tariffFollowUp = await PriceQuestion.AnswerAsync(
            "còn bãi ngầm C thì sao?",
            "Bảng giá Bãi xe nhiều tầng A: 20.000đ/giờ. Bạn cho mình biết định gửi bao lâu, mình tính luôn số tiền cụ thể nhé!",
            backend, Morning, CancellationToken.None);
        Assert.StartsWith("Bảng giá Bãi xe ngầm C: 25.000đ/giờ.", tariffFollowUp!.Reply);

        var quoteFollowUp = await PriceQuestion.AnswerAsync(
            "còn bãi ngầm C thì sao?",
            "Gửi xe 2 tiếng ở Bãi xe nhiều tầng A khoảng **40.000đ**: 40.000đ.",
            backend, Morning, CancellationToken.None);
        Assert.StartsWith("Gửi xe 2 tiếng ở Bãi xe ngầm C khoảng **50.000đ**", quoteFollowUp!.Reply);

        Assert.Null(await PriceQuestion.AnswerAsync(
            "còn bãi ngầm C thì sao?",
            "Ở Bãi xe nhiều tầng A, **Tầng G** còn nhiều chỗ trống nhất: 12/12 chỗ.",
            backend, Morning, CancellationToken.None));
        Assert.Null(await PriceQuestion.AnswerAsync(
            "còn bãi ngầm C địa chỉ ở đâu?",
            "Bảng giá Bãi xe nhiều tầng A: 20.000đ/giờ.",
            backend, Morning, CancellationToken.None));
    }

    [Theory]
    [InlineData("còn bãi ngầm C thì sao?", 10, 40_000)]
    [InlineData("còn bãi ngầm C lúc 23h ngày mai thì sao?", 23, 90_000)]
    public async Task A_price_follow_up_changing_the_lot_keeps_the_start_unless_the_user_changes_it(string followUp, int hour, int fee)
    {
        var late = new DateTimeOffset(2026, 12, 3, 23, 30, 0, TimeSpan.FromHours(7));
        var lotA = Lot(1, "Bãi xe nhiều tầng A", "30.000đ cho 90 phút đầu");
        var lotC = Lot(3, "Bãi xe ngầm C", "30.000đ cho 90 phút đầu");
        var estimates = new List<(int Lot, DateTimeOffset Start, int Minutes)>();
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([lotA, lotC])),
            (nameof(IParkingBackendClient.EstimateFeeAsync), args =>
            {
                var (lot, start, minutes) = ((int)args![0]!, (DateTimeOffset)args[1]!, (int)args[2]!);
                estimates.Add((lot, start, minutes));
                var overnight = start.Hour >= 22;
                return Task.FromResult(BackendResult<FeeQuote>.Ok(new FeeQuote(lot, $"Bãi {lot}", minutes,
                    overnight ? 90_000 : 40_000, overnight ? ["Phí qua đêm: 50.000đ"] : ["Phí ban ngày: 40.000đ"])));
            }));

        var first = await PriceQuestion.AnswerAsync("bãi nhiều tầng A đỗ từ 10h đến 12h sáng mai bao nhiêu tiền", null, backend, late, CancellationToken.None);
        var answer = await PriceQuestion.AnswerAsync(followUp, first!.Reply, backend, late, CancellationToken.None);

        var next = new DateTimeOffset(2026, 12, 4, hour, 0, 0, late.Offset);
        Assert.Equal([(1, next.AddHours(10 - hour), 120), (3, next, 120)], estimates);
        Assert.StartsWith($"Gửi xe 2 tiếng từ {hour:00}:00 04/12 ở Bãi xe ngầm C khoảng **{fee / 1000}.000đ**", answer!.Reply);
        Assert.Equal(hour >= 22, answer.Reply.Contains("Phí qua đêm", StringComparison.Ordinal));
    }

    // QA r3 B-FE-09: a new length after a fee reply is priced for the same lot and start, never drafted as a booking
    [Theory]
    [InlineData("vậy 1 tiếng thôi?", 60)]
    [InlineData("5 tiếng thì sao?", 300)]
    public async Task A_new_length_after_a_fee_reply_is_priced_for_the_same_lot_and_start(string message, int minutes)
    {
        var lotD = Lot(4, "Bãi xe ngoài trời D", "30.000đ cho 90 phút đầu");
        var asked = new List<(int Minutes, DateTimeOffset Start)>();
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([lotD])),
            (nameof(IParkingBackendClient.EstimateFeeAsync), args =>
            {
                asked.Add(((int)args![2]!, (DateTimeOffset)args[1]!));
                return Task.FromResult(BackendResult<FeeQuote>.Ok(new FeeQuote(4, lotD.Name, (int)args[2]!, 30_000, ["30.000đ cho 90 phút đầu"])));
            }));
        const string previousReply = "Gửi xe 2 tiếng từ 10:00 21/11 ở Bãi xe ngoài trời D khoảng **40.000đ**: 30.000đ cho 90 phút đầu + 10.000đ.";

        var answer = await PriceQuestion.AnswerAsync(message, previousReply, backend, Morning, CancellationToken.None);

        Assert.StartsWith($"Gửi xe {PriceQuestion.Stay(minutes)} từ 10:00 21/11 ở Bãi xe ngoài trời D khoảng **30.000đ**", answer!.Reply);
        Assert.Equal((minutes, new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.FromHours(7))), Assert.Single(asked));
        // Without an earlier fee reply the length alone stays with the model
        Assert.Null(await PriceQuestion.AnswerAsync(message, "Số dư ví của bạn hiện là **20.000đ**.", backend, Morning, CancellationToken.None));
    }

    [Fact]
    public async Task Bare_from_now_in_booking_flow_is_left_for_the_reservation_unless_price_is_asked()
    {
        var lotD = Lot(4, "Bãi xe ngoài trời D", "30.000đ cho 90 phút đầu");
        var backend = WithLots([lotD], id => BackendResult<FeeQuote>.Ok(new FeeQuote(id, lotD.Name, 270, 110_000, ["110.000đ"])));

        var suppressed = await PriceQuestion.AnswerAsync("từ bây giờ đến 6h sáng",
            "Gợi ý cho bạn: Bãi xe ngoài trời D.", backend, Morning, CancellationToken.None, inBookingFlow: true);
        var askedPrice = await PriceQuestion.AnswerAsync("từ bây giờ đến 6h sáng hết bao nhiêu tiền?",
            "Gợi ý cho bạn: Bãi xe ngoài trời D.", backend, Morning, CancellationToken.None, inBookingFlow: true);

        Assert.Null(suppressed);
        Assert.Contains("110.000đ", askedPrice?.Reply);
    }
}
