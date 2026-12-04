using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>
/// Khôi's booking chat (QA 02/12, M1–M7): "đặt chỗ cho toi o bai A, từ 5g den 7g toi nay, xe xang mau den" → "xe xăng á" →
/// "51g-12345" → "từ 5g đến 7g" → "17g đến 21h tối nay". Navi kept asking which car and drafted 17:00–20:00.
/// </summary>
public class BookingMultiTurnTests
{
    internal const string Turn1 = "đặt chỗ cho toi o bai A, từ 5g den 7g toi nay, xe xang mau den";
    internal static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(7));

    private static readonly MockParkingBackendClient Mock =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    internal static readonly ParkingLotInfo LotA = Mock.GetParkingLotsAsync(CancellationToken.None).Result[0] with { Id = 501, Name = "Bãi xe nhiều tầng A" };
    private static readonly ParkingLotInfo LotB = LotA with { Id = 502, Name = "Bãi xe ngoài trời B" };

    internal static readonly VehicleInfo Camry = new("51G-123.45", "Car", "Toyota", "Camry", "Đen", false);
    internal static readonly VehicleInfo Vios = new("30F-883.68", "Car", "Toyota", "Vios", "Bạc", false);
    internal static readonly VehicleInfo Vf8 = new("51K-999.88", "Car", "VinFast", "VF 8", "Trắng", true);

    internal static IParkingBackendClient Backend(params VehicleInfo[] vehicles) => StubBackend.Over(Mock,
        (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, LotB])),
        (nameof(IParkingBackendClient.GetUserVehiclesAsync), _ => Task.FromResult<IReadOnlyList<VehicleInfo>>(vehicles)));

    // M1 + M2 + M6
    [Theory]
    [InlineData("từ 5g den 7g toi nay", 120)]
    [InlineData("5g den 7g", 120)]
    [InlineData("17g đến 21h tối nay", 240)]          // M6: was 17:00–20:00
    [InlineData("8h tối đến 10h", 120)]
    [InlineData("5h-7h", 120)]
    [InlineData("từ 5h đến 7h tối nay", 120)]          // M2: was 05:00–19:00 = 840
    [InlineData("từ 9h tối đến 6h", 540)]              // overnight: "tối" must not reach the end
    [InlineData("11h đến 1h chiều", 120)]
    [InlineData("51g-12345", null)]                    // a plate is not a time range
    [InlineData("đặt bãi A 9g tối nay 2 tiếng", 120)]  // re-review S1: start 21:00 (below), length 120
    [InlineData("11h trưa đến 2h", 180)]               // review C3: was 900
    [InlineData("10h đến 2h", 240)]
    [InlineData("từ 9 giờ tối đến 2 giờ sáng", 300)]
    public void Reads_the_clock_ranges_Khoi_typed(string message, int? minutes) =>
        Assert.Equal(minutes, DurationMention.Find(message));

    [Theory]
    [InlineData("dat chox bai xe ngoai troi B saang mai 8h dden 10h xe 51K-111.11", "2026-12-03T08:00", 120)]
    [InlineData("Book a spot at Bai xe ngoai troi B tomorrow 8am to 10am for 51K-111.11", "2026-12-03T08:00", 120)]
    [InlineData("đặt chổ bãi ngoài trơi D ngày kia 9g sang đến trưa 12g", "2026-12-04T09:00", 180)]
    [InlineData("book tomorrow 11:30am to 12:15pm", "2026-12-03T11:30", 45)]
    [InlineData("book tomorrow 12am to 2am", "2026-12-03T00:00", 120)]
    [InlineData("book tomorrow 12pm to 2pm", "2026-12-03T12:00", 120)]
    public void Reads_booking_ranges_with_typos_part_of_day_prefixes_or_am_pm(string message, string start, int minutes)
    {
        Assert.True(DurationMention.HasClockRange(message));
        Assert.Equal(start, $"{DurationMention.FindStart(message, Now):yyyy-MM-dd'T'HH:mm}");
        Assert.Equal(minutes, DurationMention.Find(message));
    }

    [Theory]
    [InlineData(Turn1, "2026-12-02T17:00")]
    [InlineData("5h đến 7h tối", "2026-12-02T17:00")]
    [InlineData("8h tối đến 10h", "2026-12-02T20:00")]
    [InlineData("17g đến 21h tối nay", "2026-12-02T17:00")]
    [InlineData("từ 5g", "2026-12-03T05:00")]           // no part of day, 05:00 has passed → tomorrow
    [InlineData("đổi sang 8h tối nhé", "2026-12-02T20:00")]   // review G-d
    [InlineData("đặt cho mình 8 giờ mai", "2026-12-03T08:00")]  // review r1, R2
    [InlineData("đặt bãi A 9h tối nay", "2026-12-02T21:00")]
    [InlineData("gửi 2 giờ hết bao nhiêu", "0001-01-01T00:00")]  // a lone "2 giờ" is a length, not a start
    [InlineData("bắt 4g tối nay yếu quá", "0001-01-01T00:00")]   // re-review N2/S1: "4g" after a network word is the network
    [InlineData("sóng 4g tối nay chập chờn", "0001-01-01T00:00")]
    [InlineData("đặt bãi A 9g tối nay 2 tiếng", "2026-12-02T21:00")]   // re-review S1: "g" is still a clock
    [InlineData("9g sáng mai", "2026-12-03T09:00")]
    [InlineData("9g tối nhé", "2026-12-02T21:00")]
    [InlineData("đặt bãi A lúc 4g tối nay", "2026-12-02T16:00")] // "lúc" makes it a clock
    public void Reads_the_start_with_the_end_part_of_day(string message, string expected) =>
        Assert.Equal(expected, $"{DurationMention.FindStart(message, Now) ?? default:yyyy-MM-dd'T'HH:mm}");

    // M5: "xe xăng" with one petrol car → that car; the time and lot come from the same sentence
    [Fact]
    public async Task Petrol_car_named_by_fuel_is_picked_and_the_turn1_draft_is_complete()
    {
        var outcome = await Repair(Backend(Camry, Vf8), """{"lot_id":7}""", Turn1);

        Assert.Null(outcome.Reject);
        AssertDraft(outcome.Call, "51G-123.45", "2026-12-02T17:00", 120);
    }

    // M5: several petrol cars → ask only among them
    [Fact]
    public async Task Several_petrol_cars_are_asked_back_without_the_electric_one()
    {
        var outcome = await Repair(Backend(Camry, Vios, Vf8), """{"lot_id":501}""", Turn1);

        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        Assert.Contains("51G-123.45", outcome.Reject!.ErrorMessage);
        Assert.Contains("30F-883.68", outcome.Reject.ErrorMessage);
        Assert.DoesNotContain("51K-999.88", outcome.Reject.ErrorMessage);
    }

    // M4 + M3: a bare plate reply picks the car; lot and hours come from turn 1
    [Theory]
    [InlineData("51g-12345", "51G-123.45")]
    [InlineData("30f88368", "30F-883.68")]
    [InlineData("30F-883.68", "30F-883.68")]
    public async Task A_bare_plate_reply_picks_the_users_car_and_keeps_the_earlier_lot_and_hours(string reply, string expected)
    {
        var outcome = await Repair(Backend(Camry, Vios, Vf8), "{}", Turn1, "xe xăng á", reply);

        Assert.Null(outcome.Reject);
        Assert.True(outcome.PlateVerified);
        AssertDraft(outcome.Call, expected, "2026-12-02T17:00", 120);
    }

    // M2 + M3: "từ 5g đến 7g" repeats the evening hours of turn 1, not 05:00 tomorrow; a new part of day still wins
    [Theory]
    [InlineData("từ 5g đến 7g", "2026-12-02T17:00")]
    [InlineData("từ 5g sáng mai đến 7g", "2026-12-03T05:00")]
    public async Task A_bare_repeated_range_keeps_the_evening_said_before(string reply, string start)
    {
        var outcome = await Repair(Backend(Camry), """{"lot_id":501}""", Turn1, reply);

        AssertDraft(outcome.Call, "51G-123.45", start, 120);
    }

    // M3 + M6: the last stated range wins, and the model's wrong end (20:00) is corrected
    [Fact]
    public async Task The_last_range_wins_over_the_model_end()
    {
        var outcome = await Repair(Backend(Camry, Vios, Vf8),
            """{"lot_id":501,"plate_number":"51G-123.45","start_time":"2026-12-02T17:00","duration_minutes":180}""",
            Turn1, "xe xăng á", "51g-12345", "từ 5g đến 7g", "17g đến 21h tối nay");

        AssertDraft(outcome.Call, "51G-123.45", "2026-12-02T17:00", 240);
    }

    // M7: the Parking service failing (ENV-1: 500) → a friendly error, never an exception that turns the request into a 500
    [Fact]
    public async Task A_failing_lot_lookup_becomes_a_friendly_error()
    {
        var backend = StubBackend.Over(Backend(Camry),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromException<IReadOnlyList<ParkingLotInfo>>(new HttpRequestException("500"))));

        var outcome = await Repair(backend, """{"lot_id":7}""", Turn1);
        var nearby = await new ToolCallRepair(backend).RepairAsync(new LlmToolCall("c", "search_nearby_parking_lots", []),
            [LlmMessage.User("bãi ở quận 1")], Context("bãi ở quận 1"), CancellationToken.None);

        Assert.Equal(ToolCallRepair.LotsUnavailable, outcome.Reject?.ErrorCode);
        Assert.Contains("thử lại", outcome.Reject!.ErrorMessage);
        Assert.Equal("search_nearby_parking_lots", nearby.Call.Name);
    }

    [Theory]
    [InlineData("xe xăng á", false)]
    [InlineData("xe máy điện", true)]
    [InlineData("xe điện", true)]
    [InlineData("gọi điện thoại cho mình", null)]
    [InlineData("đặt bãi A", null)]
    public void Reads_the_fuel_the_user_names(string message, bool? electric) =>
        Assert.Equal(electric, BookingPhrases.ElectricMention(message));

    [Theory]
    [InlineData("xe xăng á", true)]
    [InlineData("51g-12345", true)]
    [InlineData("từ 5g đến 7g", true)]
    [InlineData("cảm ơn", false)]
    [InlineData("ngày mai", true)]   // A-NR-26: the day of the draft
    public void Resumes_an_unfinished_draft_only_when_the_user_answers_it(string reply, bool resumes)
    {
        var call = new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 });
        var asked = ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?");
        List<LlmMessage> earlier =
            [LlmMessage.User(Turn1), new() { Role = LlmRole.Assistant, ToolCalls = [call] }, LlmMessage.ToolResultFor(call, asked.ToModelPayload())];

        var resumed = ToolCallRepair.UnfinishedReservation(Context(reply), earlier);

        Assert.Equal(resumes, resumed is not null);
        if (resumed is not null) Assert.Equal(501, ToolGrounding.LotId(resumed.Arguments));
    }

    // Review C1: never redo the old draft once the user dropped it, asks something, or names a lot
    [Theory]
    [InlineData("gửi 2 tiếng ở bãi B hết bao nhiêu", false)]
    [InlineData("bãi B mở cửa lúc 6h không", false)]
    [InlineData("xe điện sạc ở đâu", false)]
    [InlineData("xe 51G-123.45 đang đỗ ở đâu", false)]
    [InlineData("đặt bãi B lúc 8h tối", false)]
    [InlineData("thôi khỏi", false)]
    [InlineData("xe điện của mình là xe nào", false)]   // review G-a
    [InlineData("xe nào cũng được, 51g-12345", true)]   // review r1: "nào" as a particle is not a question
    [InlineData("51g-12345", true)]
    [InlineData("khoan, đổi qua bãi xe ngoài trời B", true)]   // D-CM-03: a move of the draft (its lot dropped, read from the words)
    [InlineData("thôi đặt lại bãi xe nhiều tầng A", true)]    // D-CM-04
    [InlineData("đổi qua bãi B được không", false)]           // still a question
    [InlineData("đặt bãi B sáng mai 8h", false)]              // review: "sáng" folds to "sang" – a new booking, not a move
    public void Does_not_redo_the_draft_for_a_question_a_new_lot_or_a_drop(string reply, bool resumes)
    {
        var call = new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 });
        var asked = ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?");
        List<LlmMessage> justAsked =
        [
            LlmMessage.User(Turn1), new() { Role = LlmRole.Assistant, ToolCalls = [call] }, LlmMessage.ToolResultFor(call, asked.ToModelPayload()),
            LlmMessage.Assistant("Bạn muốn đặt chỗ cho xe nào?")
        ];
        List<LlmMessage> dropped = [.. justAsked, LlmMessage.User("thôi khỏi"), LlmMessage.Assistant("Dạ vâng.")];

        Assert.Equal(resumes, ToolCallRepair.UnfinishedReservation(Context(reply), justAsked) is not null);
        Assert.Null(ToolCallRepair.UnfinishedReservation(Context(reply), dropped));   // the draft is no longer the previous turn
    }

    // Review C2: a draft already made, or a dropped one, does not lend its hours or fuel to the next booking
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_booking_does_not_take_the_hours_of_an_earlier_request(bool draftWasMade)
    {
        var call = new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 });
        var result = draftWasMade
            ? ToolResult.Ok(new { draft_summary = "ok" })
            : ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?");
        const string next = "đặt bãi A cho xe 51G-123.45";
        List<LlmMessage> history =
        [
            LlmMessage.User(Turn1), new() { Role = LlmRole.Assistant, ToolCalls = [call] }, LlmMessage.ToolResultFor(call, result.ToModelPayload()),
            .. draftWasMade ? Array.Empty<LlmMessage>() : [LlmMessage.User("thôi khỏi"), LlmMessage.Assistant("Dạ vâng.")],
            LlmMessage.User(next)
        ];

        var outcome = await new ToolCallRepair(Backend(Camry, Vios, Vf8)).RepairAsync(
            new LlmToolCall("c2", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }), history, Context(next), CancellationToken.None);

        Assert.Null(outcome.Call.Arguments["start_time"]);
        Assert.Null(outcome.Call.Arguments["duration_minutes"]);
    }

    private static readonly ParkingLotInfo QaLotA = LotA with { Id = 777, Name = "QA Lot A 11020926" };

    private static IParkingBackendClient TwoLotsA(params VehicleInfo[] vehicles) => StubBackend.Over(Backend(vehicles),
        (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, QaLotA, LotB])));

    private static LlmMessage[] AskedTurn(string user, ToolResult asked)
    {
        var call = new LlmToolCall("c0", "prepare_reservation", new JsonObject { ["lot_id"] = 501 });
        return [LlmMessage.User(user), new() { Role = LlmRole.Assistant, ToolCalls = [call] }, LlmMessage.ToolResultFor(call, asked.ToModelPayload()),
            LlmMessage.Assistant(asked.ErrorMessage!)];
    }

    // QA 02/12 (J), golden rule 2: lot and car both missing → one question naming both, not the car first and the lot next turn
    [Fact]
    public async Task A_missing_car_and_a_shared_lot_letter_are_asked_together()
    {
        const string message = "đặt chỗ ở bãi A từ 5g đến 7g tối nay";
        var outcome = await new ToolCallRepair(TwoLotsA(Camry, Vf8)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        foreach (var expected in new[] { "QA Lot A", "Bãi xe nhiều tầng A", "51G-123.45", "51K-999.88", "17:00 02/12/2026" })
            Assert.Contains(expected, outcome.Reject!.ErrorMessage);
    }

    // QA 02/12 (F), golden rules 1 and 5: a plate given while the lot question is open is kept and said back; only the lot is asked
    [Fact]
    public async Task A_plate_given_while_the_lot_question_is_open_is_kept_and_only_the_lot_is_asked()
    {
        var lotQuestion = ToolResult.Error(ToolCallRepair.AmbiguousLot, "có 2 bãi trùng tên bạn nói: Bãi xe nhiều tầng A; QA Lot A 11020926. Bạn muốn chọn bãi nào?");
        List<LlmMessage> history =
        [
            LlmMessage.User("đặt chỗ ở bãi A"), LlmMessage.Assistant("Bạn muốn gửi từ mấy giờ?"),
            .. AskedTurn("từ 5g đến 7g tối nay", lotQuestion), LlmMessage.User("51G-123.45")
        ];

        var outcome = await new ToolCallRepair(TwoLotsA(Camry, Vf8)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }), history, Context("51G-123.45"), CancellationToken.None);

        Assert.Equal(ToolCallRepair.AmbiguousLot, outcome.Reject?.ErrorCode);
        var text = outcome.Reject!.ErrorMessage!;
        Assert.Contains("xe 51G-123.45", text);
        Assert.Contains("từ 17:00 02/12/2026 đến 19:00 02/12/2026", text);
        Assert.Contains("QA Lot A", text);
        Assert.DoesNotContain("xe nào", text);
    }

    // QA 02/12, golden rule 6: "tối nay 5g–7g" asked at 21:00 → say it has passed and offer a valid time
    [Fact]
    public async Task A_start_already_past_is_said_with_a_valid_time_to_pick()
    {
        const string message = "đặt chỗ ở bãi A từ 5g đến 7g tối nay";
        var outcome = await new ToolCallRepair(Backend(Camry)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }), [LlmMessage.User(message)],
            Context(message, now: Now.AddHours(11)), CancellationToken.None);

        Assert.Equal("START_IN_PAST", outcome.Reject?.ErrorCode);
        Assert.Contains("đã qua", outcome.Reject!.ErrorMessage);
        Assert.Contains("21:00 02/12/2026", outcome.Reject.ErrorMessage);
        Assert.Contains("17:00 03/12/2026", outcome.Reject.ErrorMessage);
    }

    // Review r1, R1 (golden rule 2): no lot at all is asked in the same question as the car and the time
    [Theory]
    [InlineData("đặt chỗ 8h sáng mai 2 tiếng", """{"start_time":"2026-12-03T08:00","duration_minutes":120}""", false)]
    [InlineData("đặt chỗ giúp mình", "{}", true)]
    public async Task A_missing_lot_is_asked_with_the_car_and_the_time(string message, string args, bool asksTime)
    {
        var outcome = await new ToolCallRepair(Backend(Camry, Vf8)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", (JsonObject)JsonNode.Parse(args)!), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        var text = outcome.Reject!.ErrorMessage!;
        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject.ErrorCode);
        Assert.Contains("bãi nào", text);
        Assert.Contains("51K-999.88", text);
        Assert.Equal(asksTime, text.Contains("mấy giờ"));
    }

    // Review r1, R4 (golden rule 6): the suggested time is the next one still ahead, not the past day plus one
    [Theory]
    [InlineData("đặt bãi A ngày 30/11 lúc 8h 1 tiếng", "2026-11-30T08:00", "08:00 03/12/2026")]
    [InlineData("đặt bãi A ngày 1/12 lúc 22h 1 tiếng", "2026-12-01T22:00", "22:00 02/12/2026")]
    public async Task The_suggested_time_is_the_next_one_ahead(string message, string start, string suggested)
    {
        var outcome = await new ToolCallRepair(Backend(Camry)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501, ["start_time"] = start, ["duration_minutes"] = 60 }),
            [LlmMessage.User(message)], Context(message, now: Now.AddHours(11)), CancellationToken.None);

        Assert.Equal("START_IN_PAST", outcome.Reject?.ErrorCode);
        Assert.Contains($"đặt lúc {suggested}", outcome.Reject!.ErrorMessage);
    }

    // Review G-c: a price question asked before any booking does not lend its hours to the booking that follows
    [Fact]
    public async Task A_price_question_before_the_booking_does_not_fill_its_hours()
    {
        const string next = "đặt bãi A cho xe 51G-123.45";
        List<LlmMessage> history =
            [LlmMessage.User("gửi 3 tiếng ở bãi A từ 8h tối hết bao nhiêu"), LlmMessage.Assistant("Gửi 3 tiếng ở bãi A hết 60.000đ."), LlmMessage.User(next)];

        var outcome = await new ToolCallRepair(Backend(Camry, Vf8)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }), history, Context(next), CancellationToken.None);

        Assert.Null(outcome.Call.Arguments["duration_minutes"]);
        Assert.Null(outcome.Call.Arguments["start_time"]);
    }

    // Review G-d, golden rule 3: "đổi sang 8h tối" redoes the open draft at 20:00, keeping its lot, car and length
    [Fact]
    public async Task Changing_the_hour_of_an_open_draft_keeps_its_other_slots()
    {
        var call = new LlmToolCall("c0", "prepare_reservation", new JsonObject
            { ["lot_id"] = 501, ["plate_number"] = "51G-123.45", ["start_time"] = "2026-12-02T17:00", ["duration_minutes"] = 120 });
        List<LlmMessage> history =
        [
            LlmMessage.User(Turn1), new() { Role = LlmRole.Assistant, ToolCalls = [call] },
            LlmMessage.ToolResultFor(call, ToolResult.Ok(new { draft_summary = "ok", lot = new { lot_id = 501 } }).ToModelPayload()),
            LlmMessage.Assistant("Bản nháp 17:00–19:00."), LlmMessage.User("đổi sang 8h tối nhé")
        ];

        var resumed = ToolCallRepair.UnfinishedReservation(Context("đổi sang 8h tối nhé"), history[..^1]);
        Assert.NotNull(resumed);
        var outcome = await new ToolCallRepair(Backend(Camry, Vf8)).RepairAsync(resumed, history, Context("đổi sang 8h tối nhé"), CancellationToken.None);

        Assert.Null(outcome.Reject);
        AssertDraft(outcome.Call, "51G-123.45", "2026-12-02T20:00", 120);
    }

    // Re-review S2 + suggestion: what counts as correcting the previous turn's draft (which then replaces its card)
    [Theory]
    [InlineData("đổi sang 8h tối nhé", true)]
    [InlineData("đổi sang mai", true)]
    [InlineData("lấy xe 51K-999.88", true)]
    [InlineData("cả xe 30A-678.90 nữa", false)]      // another car on top, both cards stay
    [InlineData("thêm xe 51K-999.88 nữa nhé", false)]
    [InlineData("đợi chút", false)]
    [InlineData("chuyển khoản được không", false)]
    [InlineData("mình thấy ok", false)]
    public void Tells_a_correction_from_an_extra_booking(string message, bool corrects)
    {
        var call = new LlmToolCall("c0", "prepare_reservation", new JsonObject { ["lot_id"] = 501, ["plate_number"] = "51G-123.45" });
        List<LlmMessage> earlier =
        [
            LlmMessage.User(Turn1), new() { Role = LlmRole.Assistant, ToolCalls = [call] },
            LlmMessage.ToolResultFor(call, ToolResult.Ok(new { draft_summary = "ok" }).ToModelPayload()), LlmMessage.Assistant("Bản nháp 17:00.")
        ];

        Assert.Equal(corrects, ToolCallRepair.CorrectsPreviousDraft(Context(message), earlier));
    }

    // QA 02/12 (J), golden rule 4: only a plain drop right after a draft or its question ends the booking
    [Theory]
    [InlineData("thôi khỏi", true)]
    [InlineData("Thôi, không đặt nữa nhé.", true)]
    [InlineData("huỷ đi", true)]
    [InlineData("hok đặt nữa", true)]
    [InlineData("ko cần nữa", true)]
    [InlineData("không huỷ", false)]           // review r1, R3: a negated drop keeps the booking
    [InlineData("ko huy nha", false)]
    [InlineData("k huỷ", false)]
    [InlineData("Không, thôi khỏi", true)]     // re-review N1: "no" to the question, then a drop
    [InlineData("ko, thôi", true)]
    [InlineData("thôi không huỷ nữa", false)]
    [InlineData("thôi đặt đi", false)]
    [InlineData("huỷ đặt chỗ ABC123", false)]
    [InlineData("51g-12345", false)]
    public void Drops_the_draft_only_for_a_plain_drop(string message, bool drops)
    {
        var asked = AskedTurn(Turn1, ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?"));

        Assert.Equal(drops, ToolCallRepair.DropsDraft(message, asked));
        Assert.False(ToolCallRepair.DropsDraft(message, [.. asked, LlmMessage.User("cảm ơn"), LlmMessage.Assistant("Dạ.")]));
    }

    // QA run H: the model lists the vehicles instead of drafting; the plate sits in a long sentence
    [Fact]
    public async Task A_booking_sentence_answered_with_the_vehicle_list_becomes_the_draft()
    {
        const string message = "đặt chỗ ở bãi A, 51G-12345, 17g đến 21h tối nay";
        Assert.Equal(["51G-12345"], PlateNumber.FindIn(message));

        var outcome = await new ToolCallRepair(Backend(Camry, Vf8)).RepairAsync(new LlmToolCall("c1", "get_my_vehicles", []),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal("prepare_reservation", outcome.Call.Name);
        AssertDraft(outcome.Call, "51G-123.45", "2026-12-02T17:00", 240);
    }

    // QA runs I and F: "bãi A" names two lots → ask, even after the plate reply and when the model picked a listed lot
    [Fact]
    public async Task A_lot_letter_shared_by_two_lots_is_asked_back()
    {
        var qaLot = LotA with { Id = 777, Name = "QA Lot A 11020926" };
        var backend = StubBackend.Over(Backend(Camry, Vf8),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, qaLot, LotB])));
        var search = new LlmToolCall("s1", "get_parking_lots", new JsonObject { ["area_keyword"] = "A" });
        var listed = (JsonObject)JsonNode.Parse("""{"status":"ok","data":{"lots":[{"lot_id":501},{"lot_id":777}]}}""")!;
        List<LlmMessage> history =
        [
            LlmMessage.User("đặt chỗ cho toi o bai A, từ 5g den 7g toi nay"), LlmMessage.ToolResultFor(search, listed),
            LlmMessage.Assistant("Bạn muốn đặt chỗ cho xe nào?"), LlmMessage.User("51g-12345")
        ];

        var outcome = await new ToolCallRepair(backend).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 777 }), history, Context("51g-12345"), CancellationToken.None);

        Assert.Equal(ToolCallRepair.AmbiguousLot, outcome.Reject?.ErrorCode);
        Assert.Contains("QA Lot A", outcome.Reject!.ErrorMessage);
        Assert.Contains("Bãi xe nhiều tầng A", outcome.Reject.ErrorMessage);
    }

    // Live 02/12 23:30, R-A: "7g17g" (two messages typed fast) is 7h then 17h, never 7:17; the last range is the one meant
    [Theory]
    [InlineData("từ 5g đến 7g17g đến 21h tối nay", 240)]
    [InlineData("8h30 đến 10h", 90)]
    public void Minutes_never_take_the_next_hour(string message, int minutes) =>
        Assert.Equal(minutes, DurationMention.Find(message));

    // QA r4 (live 03/12): times the user typed were dropped and asked again. The same parsers decide "the user gave a time".
    [Theory]
    [InlineData("đặt chỗ bãi xe nhiều tầng A tối mai 19h-21h cho xe 51G-123.45", "2026-12-03T19:00", 120)]
    [InlineData("đặt bãi xe nhiều tầng A tối mai 19h–21h", "2026-12-03T19:00", 120)]
    [InlineData("đặt bãi xe nhiều tầng A ngày 04/12 từ 8:00 đến 10:00", "2026-12-04T08:00", 120)]   // D-RC-02: the numeric date is read too
    [InlineData("đặt bãi A từ 8:30 đến 10:00 sáng mai", "2026-12-03T08:30", 90)]
    [InlineData("đặt bãi xe nhiều tầng A xe 51G-123.45 tối mai 19h, đặt 2 tiếng", "2026-12-03T19:00", 120)]
    [InlineData("đặt bãi A 19g đến 21g", "2026-12-02T19:00", 120)]
    [InlineData("đặt bãi A 2 tiếng từ 19h", "2026-12-02T19:00", 120)]
    public void Reads_the_times_QA_r4_typed(string message, string start, int minutes)
    {
        Assert.Equal(minutes, DurationMention.Find(message));
        Assert.Equal(start, $"{DurationMention.FindStart(message, Now):yyyy-MM-dd'T'HH:mm}");
    }

    [Theory]
    [InlineData("đặt bãi A từ 8h", "2026-12-03T08:00")]
    [InlineData("đặt bãi A 5g chiều mai", "2026-12-03T17:00")]
    [InlineData("đặt bãi A tối mai 19h", "2026-12-03T19:00")]
    public void Reads_a_start_without_an_end(string message, string start)
    {
        Assert.Null(DurationMention.Find(message));
        Assert.Equal(start, $"{DurationMention.FindStart(message, Now):yyyy-MM-dd'T'HH:mm}");
    }

    // QA r4 root cause: the model drafted, then called prepare_reservation again in the same turn; the first draft closed the
    // request after the user's message, so the second round dropped the hours and asked "đến mấy giờ" again
    [Theory]
    [InlineData("đặt chỗ bãi xe nhiều tầng A tối mai 19h-21h cho xe 51G-123.45", """{"lot_id":501,"start_time":"2026-12-03T19:00","plate_number":"51G-123.45"}""")]
    [InlineData("đặt bãi xe nhiều tầng A xe 51G-123.45 tối mai 19h, đặt 2 tiếng", """{"lot_id":501,"start_time":"2026-12-03T19:00"}""")]
    [InlineData("đặt bãi xe nhiều tầng A ngày 03/12 từ 19:00 đến 21:00 xe 51G-123.45", """{"lot_id":501,"start_time":"2026-12-03T19:00","duration_minutes":120}""")]
    public async Task A_second_draft_round_in_the_same_turn_keeps_the_users_hours(string message, string secondArgs)
    {
        var first = new LlmToolCall("c1", "prepare_reservation", (JsonObject)JsonNode.Parse("""{"lot_id":501}""")!);
        List<LlmMessage> history =
        [
            LlmMessage.User(message), new() { Role = LlmRole.Assistant, ToolCalls = [first] },
            LlmMessage.ToolResultFor(first, ToolResult.Ok(new { draft_summary = "ok", lot = new { lot_id = 501 } }).ToModelPayload())
        ];
        var second = new LlmToolCall("c2", "prepare_reservation", (JsonObject)JsonNode.Parse(secondArgs)!);

        var outcome = await new ToolCallRepair(Backend(Camry, Vf8)).RepairAsync(second, history, Context(message), CancellationToken.None);

        Assert.True(outcome.Reject is null, outcome.Reject?.ErrorMessage);
        AssertDraft(outcome.Call, "51G-123.45", "2026-12-03T19:00", 120);
    }

    // QA r4: "ngày 04/12 từ 8:00 đến 10:00" – the model's correct times were dropped because "8:00" was not read as a time
    [Fact]
    public async Task A_colon_clock_with_a_numeric_date_keeps_the_models_draft()
    {
        const string message = "đặt bãi xe nhiều tầng A ngày 04/12 từ 8:00 đến 10:00 xe 51G-123.45";

        var outcome = await Repair(Backend(Camry, Vf8), """{"lot_id":501,"start_time":"2026-12-04T08:00","duration_minutes":120}""", message);

        Assert.True(outcome.Reject is null, outcome.Reject?.ErrorMessage);
        AssertDraft(outcome.Call, "51G-123.45", "2026-12-04T08:00", 120);
    }

    // QA r3 A-NR-07: the car named after Navi asked which car fills the draft instead of listing the cars
    [Fact]
    public async Task A_plate_typed_after_the_car_question_completes_the_draft()
    {
        LlmToolCall Model(string turn) => turn.StartsWith("xe ")
            ? new("v", "get_my_vehicles", [])
            : new("c", "prepare_reservation", (JsonObject)JsonNode.Parse("""{"lot_id":501}""")!);

        var outcome = await Live(Backend(Camry, Vf8), Model, "đặt chỗ bãi xe nhiều tầng A tối mai từ 19h đến 21h", "xe 51K-999.88");

        Assert.Equal("prepare_reservation", outcome.Call.Name);
        Assert.True(outcome.Reject is null, outcome.Reject?.ErrorMessage);
        var args = new ToolArguments(outcome.Call.Arguments);
        Assert.Equal("51K-999.88", args.GetString("plate_number"));
        Assert.Equal(120, args.GetInt("duration_minutes"));
    }

    private static readonly DateTimeOffset Late = new(2026, 12, 2, 23, 29, 0, TimeSpan.FromHours(7));

    /// <summary>Runs the turns like the orchestrator: the model drafts <paramref name="model"/> each turn, the history keeps 16 messages.</summary>
    private static async Task<ToolCallRepair.Outcome> Live(IParkingBackendClient backend, Func<string, LlmToolCall> model, params string[] turns)
    {
        var history = new List<LlmMessage>();
        ToolCallRepair.Outcome? outcome = null;
        foreach (var turn in turns)
        {
            history.Add(LlmMessage.User(turn));
            outcome = await new ToolCallRepair(backend).RepairAsync(model(turn), history, Context(turn, now: Late), CancellationToken.None);
            var result = outcome.Reject ?? ToolResult.Error("TEST", "unexpected");
            history.AddRange([new() { Role = LlmRole.Assistant, ToolCalls = [outcome.Call] }, LlmMessage.ToolResultFor(outcome.Call, result.ToModelPayload()),
                LlmMessage.Assistant(result.ErrorMessage!), LlmMessage.Assistant(result.ErrorMessage!)]);
            var start = Math.Max(0, history.Count - 16);
            while (!history[start].IsUserText) start++;
            history = history[start..];
        }
        return outcome!;
    }

    private static LlmToolCall Drafts(string _) => new("c", "prepare_reservation", []);

    private static readonly string[] LiveTurns = ["đặt chỗ cho toi o bai A, từ 5g den 7g toi nay, xe xang mau den", "xe xăng á", "51g-12345"];

    // Live 02/12 23:30, R-A + R-B: with or without the glued turn, "từ 5g đến 7g" stays 17:00 (past → 17:00 tomorrow offered)
    // and the two "A" lots are asked again even after the turn naming them left the 16-message history
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_bare_range_keeps_the_evening_and_the_shared_lot_question(bool glued)
    {
        string[] turns = [.. LiveTurns, .. glued ? ["từ 5g đến 7g17g đến 21h tối nay"] : Array.Empty<string>(), "từ 5g đến 7g", "từ 5g đến 7g"];
        var outcome = await Live(TwoLotsA(Camry, Vf8), Drafts, turns);

        var text = outcome.Reject!.ErrorMessage!;
        Assert.Equal(ToolCallRepair.AmbiguousLot, outcome.Reject.ErrorCode);
        foreach (var expected in new[] { "QA Lot A", "Bãi xe nhiều tầng A", "xe 51G-123.45", "17:00 02/12/2026 đã qua", "17:00 03/12/2026" })
            Assert.True(text.Contains(expected), text);
        Assert.DoesNotContain("tên bãi hoặc khu vực", text);
        Assert.Equal(120, outcome.Call.Arguments["duration_minutes"]?.GetValue<int>());
    }

    // Live 02/12 23:30, R-C: a lot that does not exist is said so with the open choice; naming one of them, even when the model
    // looks the lot up instead, drafts it with the kept car and hours
    [Fact]
    public async Task A_lot_named_after_the_question_is_drafted_and_an_unknown_one_is_said()
    {
        LlmToolCall Model(string turn) => turn.StartsWith("bãi")
            ? new("c", "get_parking_lots", new JsonObject { ["area_keyword"] = turn })
            : Drafts(turn);
        string[] turns = [.. LiveTurns, "từ 5g đến 7g", "17g đến 21h tối mai"];

        var unknown = await Live(TwoLotsA(Camry, Vf8), Model, [.. turns, "bãi xe ngoài trời A"]);
        var picked = await Live(TwoLotsA(Camry, Vf8), Model, [.. turns, "bãi xe ngoài trời A", "bãi xe nhiều tầng A"]);

        Assert.Equal("prepare_reservation", unknown.Call.Name);
        Assert.Contains("không tìm thấy bãi", unknown.Reject!.ErrorMessage);
        Assert.Contains("QA Lot A", unknown.Reject.ErrorMessage);
        Assert.Contains("từ 17:00 03/12/2026 đến 21:00 03/12/2026", unknown.Reject.ErrorMessage);
        Assert.DoesNotContain("Bãi xe ngoài trời B", unknown.Reject.ErrorMessage);
        Assert.Null(picked.Reject);
        AssertDraft(picked.Call, "51G-123.45", "2026-12-03T17:00", 240);
    }

    // Review 03/12 (1, 2, 3, 10): a part of day holds only where it was said, sets only the start, and never comes from "tôi"/"tới"/"hôm qua"
    [Theory]
    [InlineData("tối nay từ 9g đến 6g", 540)]
    [InlineData("tối nay từ 11g đến 2g", 180)]
    [InlineData("từ 5g đến 7g3017g đến 21h", 240)]
    public void A_separate_part_of_day_sets_only_the_start(string message, int minutes) =>
        Assert.Equal(minutes, DurationMention.Find(message));

    [Theory]
    [InlineData("tối nay bận, đặt 9g đến 11g ngày mai", "2026-12-03T09:00")]
    [InlineData("từ 5g đến 7g tối nay, đổi thành 9g đến 11g", "2026-12-02T09:00")]   // "nay" is today (DayMention)
    [InlineData("tôi nay muốn đặt 8g đến 10g", "2026-12-02T08:00")]
    [InlineData("từ trước tới nay hay gửi lúc 8h", "2026-12-02T08:00")]
    [InlineData("9g đến 11g, tối hôm qua mình có đặt", "2026-12-03T09:00")]
    [InlineData("từ 5g đến 7g 17 h30", "2026-12-03T05:00")]
    public void A_part_of_day_from_another_clause_or_word_does_not_shift_the_hours(string message, string expected) =>
        Assert.Equal(expected, $"{DurationMention.FindStart(message, Now) ?? default:yyyy-MM-dd'T'HH:mm}");

    [Fact]
    public void A_new_bare_range_after_an_evening_start_stays_morning_unless_the_request_said_evening()
    {
        var evening = new DateTimeOffset(2026, 12, 2, 17, 0, 0, TimeSpan.FromHours(7));
        Assert.Equal("2026-12-03T09:00", $"{DurationMention.FindStart("9g đến 11g", Now, evening):yyyy-MM-dd'T'HH:mm}");
        Assert.Equal("2026-12-02T17:00", $"{DurationMention.FindStart("5g đến 7g", Now, evening):yyyy-MM-dd'T'HH:mm}");
        Assert.Equal("2026-12-02T21:00", $"{DurationMention.FindStart("9g đến 11g", Now, evening, "toi"):yyyy-MM-dd'T'HH:mm}");
    }

    // Review 03/12 (6, 7): the letter check reads diacritics, the last letter said, and any separator
    [Theory]
    [InlineData("bãi xe ngoài trời ở quận 1", 502)]
    [InlineData("bãi xe ngoài trời ạ", 502)]
    [InlineData("bãi xe ngoài trời k có chỗ hả", 502)]
    [InlineData("bãi xe ngoài trời A, không, bãi xe ngoài trời B", 502)]
    [InlineData("bãi xe ngoài trời  A", null)]
    [InlineData("bãi xe ngoài trời - A", null)]
    public void A_lot_letter_differing_from_the_one_typed_is_not_that_lot(string message, int? lotId) =>
        Assert.Equal(lotId, LotNameMatcher.FindMentioned(message, [LotA, QaLotA, LotB]) is [var only] ? only.Id : null);

    // Review 03/12 (4): only an open lot question turns a lookup into the draft; a time question or a browse stays a lookup
    [Theory]
    [InlineData(true, "bãi xe ngoài trời B", "get_parking_lots")]
    [InlineData(false, "tìm bãi xe ngoài trời B", "get_parking_lots")]
    [InlineData(false, "bãi xe ngoài trời B", "prepare_reservation")]
    public async Task Only_an_open_lot_question_turns_a_lookup_into_the_draft(bool timeAsked, string reply, string expected)
    {
        var asked = timeAsked
            ? ToolResult.Error("START_IN_PAST", "giờ bắt đầu đã qua.")
            : new ToolResult { Success = false, ErrorCode = ToolCallRepair.AmbiguousLot, ErrorMessage = "có 2 bãi trùng tên bạn nói.", Data = new { candidates = new[] { new { lot_id = 501 }, new { lot_id = 777 } } } };
        List<LlmMessage> history = [.. AskedTurn(Turn1, asked), LlmMessage.User(reply)];

        var outcome = await new ToolCallRepair(TwoLotsA(Camry)).RepairAsync(
            new LlmToolCall("c1", "get_parking_lots", new JsonObject { ["area_keyword"] = reply }), history, Context(reply), CancellationToken.None);

        Assert.Equal(expected, outcome.Call.Name);
    }

    // Review 03/12 (5, 12): a lot named now that does not exist is said so even while turn 1 is in the history, and never becomes
    // an earlier lot; a plain "bãi gần tôi" is not a lot name
    [Fact]
    public async Task A_lot_named_now_that_does_not_exist_is_said_so_and_not_swapped_for_an_earlier_one()
    {
        var shared = await Live(TwoLotsA(Camry, Vf8), Drafts, [LiveTurns[0], "bãi xe ngoài trời A"]);
        var single = await Live(TwoLotsA(Camry, Vf8), Drafts, ["đặt bãi xe ngoài trời B từ 9g tối nay", "bãi xe ngoài trời A"]);
        var plain = await Live(TwoLotsA(Camry, Vf8), Drafts, [LiveTurns[0], "51g-12345, chọn bãi gần tôi"]);

        Assert.Contains("không tìm thấy bãi", shared.Reject!.ErrorMessage);
        Assert.Contains("QA Lot A", shared.Reject.ErrorMessage);
        Assert.Contains("không tìm thấy bãi", single.Reject!.ErrorMessage);
        Assert.Null(ToolGrounding.LotId(single.Call.Arguments));
        Assert.DoesNotContain("không tìm thấy", plain.Reject!.ErrorMessage);
    }

    // Staff review 03/12, S3: a generic "bãi …" is not a lot name, so it is never "not found"
    [Theory]
    [InlineData("bãi xe ô tô")]
    [InlineData("bãi ở quận 1")]
    [InlineData("bãi gửi xe máy")]
    public async Task A_generic_lot_word_is_not_said_not_found(string reply)
    {
        var outcome = await Live(TwoLotsA(Camry, Vf8), Drafts, [LiveTurns[0], reply]);

        Assert.DoesNotContain("không tìm thấy", outcome.Reject!.ErrorMessage);
    }

    // Staff review 03/12, S2: a loose match of another lot does not replace the lot settled earlier while the lot is not asked
    [Fact]
    public async Task A_loose_match_does_not_replace_the_settled_lot()
    {
        var landmark = LotA with { Id = 900, Name = "Bãi xe Vincom Landmark 81 Tầng Hầm" };
        var backend = StubBackend.Over(Backend(Camry, Vf8),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, LotB, landmark])));

        var outcome = await Live(backend, Drafts, ["đặt bãi xe nhiều tầng A từ 9g tối nay", "xe xăng, gần landmark 81"]);

        Assert.Equal(501, ToolGrounding.LotId(outcome.Call.Arguments));
    }

    // Staff review 03/12, S3: "tối nay" of a finished request does not make the next request's "9g đến 11g" evening
    [Fact]
    public async Task A_part_of_day_does_not_reach_into_a_new_request()
    {
        var call = new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 });
        const string next = "đặt bãi A 9g đến 11g";
        List<LlmMessage> history =
        [
            LlmMessage.User("đặt bãi A tối nay 8h 2 tiếng"), new() { Role = LlmRole.Assistant, ToolCalls = [call] },
            LlmMessage.ToolResultFor(call, ToolResult.Ok(new { draft_summary = "ok" }).ToModelPayload()), LlmMessage.Assistant("Bản nháp."),
            LlmMessage.User(next)
        ];

        var outcome = await new ToolCallRepair(Backend(Camry)).RepairAsync(
            new LlmToolCall("c2", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }), history, Context(next), CancellationToken.None);

        Assert.Equal("2026-12-03T09:00", new ToolArguments(outcome.Call.Arguments).GetString("start_time"));
    }

    // Live 03/12 (d4375af9): "à đổi thành từ 5g đến 9g" after a draft became prepare_cancellation #123456 (a made-up id) →
    // the draft again with the new hours; a cancel of an id never shown is asked back, a shown id passes
    private static LlmToolCall CancelsMadeUpBooking(string turn) => turn.Contains("đổi") || turn.Contains("huỷ")
        ? new("c", "prepare_cancellation", new JsonObject { ["reservation_id"] = 123456 })
        : Drafts(turn);

    [Fact]
    public async Task A_change_after_a_draft_read_as_a_cancellation_redoes_the_draft()
    {
        var outcome = await Live(TwoLotsA(Camry, Vf8), CancelsMadeUpBooking,
            "đặt chỗ bãi A tối mai từ 5g đến 7g", "bãi xe nhiều tầng A, xe 51G-123.45", "à đổi thành từ 5g đến 9g");

        Assert.Equal("prepare_reservation", outcome.Call.Name);
        Assert.Null(outcome.Reject);
        AssertDraft(outcome.Call, "51G-123.45", "2026-12-03T17:00", 240);
    }

    [Fact]
    public async Task A_cancellation_of_a_booking_id_never_shown_is_asked_back()
    {
        var made = await Live(TwoLotsA(Camry, Vf8), CancelsMadeUpBooking, "đặt chỗ bãi A tối mai từ 5g đến 7g", "bãi xe nhiều tầng A, xe 51G-123.45", "huỷ đặt chỗ đó");
        var typed = await new ToolCallRepair(Backend(Camry)).RepairAsync(new LlmToolCall("c", "prepare_cancellation", new JsonObject { ["reservation_id"] = 123456 }),
            [LlmMessage.User("huỷ đặt chỗ #123456")], Context("huỷ đặt chỗ #123456"), CancellationToken.None);

        Assert.Equal(ToolCallRepair.BookingIdUnknown, made.Reject?.ErrorCode);
        Assert.Equal("prepare_cancellation", made.Call.Name);
        Assert.Null(typed.Reject);
        Assert.Equal("prepare_cancellation", typed.Call.Name);
    }

    // Staff review 03/12 (S2, S3): a bare number in the change ("9g") is not a seen booking id, and a change the server cannot read
    // ("lùi 1 tiếng") is asked, not rebuilt as the old draft
    [Fact]
    public async Task A_number_in_the_hours_is_not_a_booking_id_and_an_unreadable_change_is_asked()
    {
        LlmToolCall Model(string id) => new("c", "prepare_cancellation", new JsonObject { ["reservation_id"] = int.Parse(id) });
        var cancel = await new ToolCallRepair(Backend(Camry)).RepairAsync(Model("9"), [LlmMessage.User("huỷ từ 5g đến 9g")], Context("huỷ từ 5g đến 9g"), CancellationToken.None);
        var shifted = await Live(TwoLotsA(Camry, Vf8), t => t.StartsWith("lùi") ? Model("123456") : Drafts(t),
            "đặt chỗ bãi A tối mai từ 5g đến 7g", "bãi xe nhiều tầng A, xe 51G-123.45", "lùi 1 tiếng");

        Assert.Equal(ToolCallRepair.BookingIdUnknown, cancel.Reject?.ErrorCode);
        Assert.Equal("MISSING_FIELDS", shifted.Reject?.ErrorCode);
        Assert.Contains("mấy giờ", shifted.Reject!.ErrorMessage);
    }

    // N-14: "thêm xe 51K-…" names a car the server can read, so it is not asked back like "thêm 1 tiếng"
    [Theory]
    [InlineData("thêm xe 51K-999.88", false)]
    [InlineData("thêm 1 tiếng", true)]
    [InlineData("them 2 tieng nua", true)]
    public async Task Them_with_a_plate_is_read_and_them_with_a_length_is_asked(string change, bool asked)
    {
        LlmToolCall Model(string turn) => turn.StartsWith("thêm") || turn.StartsWith("them")
            ? new("c", "prepare_cancellation", new JsonObject { ["reservation_id"] = 123456 })
            : Drafts(turn);
        var outcome = await Live(TwoLotsA(Camry, Vf8), Model, "đặt chỗ bãi A tối mai từ 5g đến 7g", "bãi xe nhiều tầng A, xe 51G-123.45", change);

        if (asked)
        {
            Assert.Equal("MISSING_FIELDS", outcome.Reject?.ErrorCode);
            return;
        }
        Assert.Null(outcome.Reject);
        AssertDraft(outcome.Call, "51K-999.88", "2026-12-03T17:00", 120);
    }

    // Review 03/12 (8): the model drafting the lot answer itself, after the earlier turns left the history, keeps car and hours
    [Fact]
    public async Task A_lot_answer_drafted_by_the_model_keeps_the_asked_car_and_hours()
    {
        var picked = await Live(TwoLotsA(Camry, Vf8), Drafts, [.. LiveTurns, "từ 5g đến 7g", "17g đến 21h tối mai", "bãi xe nhiều tầng A"]);

        Assert.Null(picked.Reject);
        AssertDraft(picked.Call, "51G-123.45", "2026-12-03T17:00", 240);
    }

    // Review 03/12 (11): a malformed candidates list in history never throws
    [Fact]
    public async Task A_malformed_lot_choice_in_history_does_not_throw()
    {
        var asked = new ToolResult { Success = false, ErrorCode = ToolCallRepair.AmbiguousLot, ErrorMessage = "bãi nào?", Data = new { candidates = "bad" } };
        List<LlmMessage> history = [.. AskedTurn("đặt chỗ", asked), LlmMessage.User("xe xăng á")];

        var outcome = await new ToolCallRepair(TwoLotsA(Camry)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", []), history, Context("xe xăng á"), CancellationToken.None);

        Assert.Equal("prepare_reservation", outcome.Call.Name);
    }

    // Review C6: the directions guard must not turn a Parking outage into a 500
    [Fact]
    public async Task Missing_directions_skips_when_the_lots_cannot_be_loaded()
    {
        var backend = StubBackend.Over(Mock,
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromException<IReadOnlyList<ParkingLotInfo>>(new HttpRequestException("500"))));
        const string message = "đi tới bãi An Khang bao xa";
        var context = Context(message, new GeoPoint(10.85, 106.79));

        Assert.Null(await new ToolCallRepair(backend).MissingDirectionsAsync(context, [LlmMessage.User(message)], CancellationToken.None));
    }

    [Fact]
    public async Task A_reservation_with_lot_owned_plate_and_start_but_no_duration_asks_for_end_time()
    {
        const string message = "đặt chỗ bãi A xe 51G-123.45 tối mai vào 18h";
        var call = new LlmToolCall("c1", "prepare_reservation",
            new JsonObject { ["lot_id"] = 501, ["plate_number"] = "51G-123.45", ["start_time"] = "2026-12-03T18:00" });

        var outcome = await new ToolCallRepair(Backend(Camry)).RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.NotNull(outcome.Reject);
        Assert.Equal("MISSING_FIELDS", outcome.Reject.ErrorCode);
        Assert.Contains("đến mấy giờ", outcome.Reject.ErrorMessage);
        Assert.Contains(LotA.Name, outcome.Reject.ErrorMessage);
        Assert.Contains("51G-123.45", outcome.Reject.ErrorMessage);
        Assert.DoesNotContain("Hãy hỏi", outcome.Reject.ErrorMessage);
        Assert.DoesNotContain("Còn thiếu", outcome.Reject.ErrorMessage);
    }

    // QA r3: plain-text booking messages start a fresh prepare_reservation for signed-in users, never for questions, cancellations, or guests.
    [Theory]
    [InlineData("đặt bãi xe nhiều tầng A xe 51G-123.45 tối mai 19h, đặt 2 tiếng", true)]
    [InlineData("đặt bãi xe ngoài trời B tối mai 20h-22h", true)]
    [InlineData("đặt chỗ", true)]
    [InlineData("giữ chỗ bãi A", true)]
    [InlineData("book bãi A", true)]
    [InlineData("bãi nào đắt nhất", false)]
    [InlineData("giá đặt chỗ bao nhiêu", false)]
    [InlineData("huỷ đặt chỗ", false)]
    [InlineData("thôi không đặt nữa", false)]
    [InlineData("bãi A còn chỗ không?", false)]
    [InlineData("xem đặt chỗ của tôi", false)]
    [InlineData("[HỆ THỐNG] Báo đặt chỗ thành công", false)]
    [InlineData("mình đã đặt chỗ hôm qua rồi", false)]
    public void Starts_a_fresh_reservation_only_for_authenticated_booking_requests(string message, bool starts)
    {
        var started = ToolCallRepair.StartedReservation(Context(message));

        Assert.Equal(starts, started is not null);
        if (started is not null) Assert.Equal("prepare_reservation", started.Name);
        Assert.Null(ToolCallRepair.StartedReservation(Context(message, userId: null)));
    }

    // QA r3: "tối mai 19h, đặt 2 tiếng" parses tomorrow 19:00 and a follow-up hour edit preserves tomorrow's date.
    [Fact]
    public async Task Started_reservation_reads_prefix_day_clock_and_keeps_tomorrow_on_hour_change()
    {
        var backend = Backend(Camry);
        const string turn1 = "đặt bãi xe nhiều tầng A xe 51G-123.45 tối mai 19h, đặt 2 tiếng";
        var started = ToolCallRepair.StartedReservation(Context(turn1));
        Assert.NotNull(started);

        var first = await new ToolCallRepair(backend).RepairAsync(started, [LlmMessage.User(turn1)], Context(turn1), CancellationToken.None);
        Assert.Null(first.Reject);
        AssertDraft(first.Call, "51G-123.45", "2026-12-03T19:00", 120);

        const string turn2 = "đổi thành 20h đến 22h";
        List<LlmMessage> earlier =
        [
            LlmMessage.User(turn1),
            new() { Role = LlmRole.Assistant, ToolCalls = [first.Call] },
            LlmMessage.ToolResultFor(first.Call, ToolResult.Ok(new { draft_summary = "ok", lot = new { lot_id = 501 } }).ToModelPayload()),
            LlmMessage.Assistant("Đã soạn bản nháp.")
        ];
        var resumed = ToolCallRepair.UnfinishedReservation(Context(turn2), earlier);
        Assert.NotNull(resumed);

        var second = await new ToolCallRepair(backend).RepairAsync(resumed, [.. earlier, LlmMessage.User(turn2)], Context(turn2), CancellationToken.None);
        Assert.Null(second.Reject);
        AssertDraft(second.Call, "51G-123.45", "2026-12-03T20:00", 120);
    }

    // QA r3: a vehicle named by brand or model picks the single matching car and narrows ambiguous matches.
    [Theory]
    [InlineData("xe Vios", "30F-883.68")]
    [InlineData("xe vf8", "51K-999.88")]
    [InlineData("xe vf 8", "51K-999.88")]
    [InlineData("xe Toyota Vios", "30F-883.68")]
    public async Task A_vehicle_named_by_model_or_brand_picks_the_only_match(string reply, string expectedPlate)
    {
        var asked = new ToolResult
        {
            Success = false,
            ErrorCode = ToolCallRepair.VehicleChoiceNeeded,
            ErrorMessage = "bạn muốn đặt chỗ cho xe nào?",
            Data = new { vehicles = new[] { new { plate_number = Vios.PlateNumber, brand = Vios.Brand, model = Vios.Model }, new { plate_number = Vf8.PlateNumber, brand = Vf8.Brand, model = Vf8.Model } } }
        };
        List<LlmMessage> earlier = [.. AskedTurn("đặt bãi A tối mai 19h-21h", asked)];

        var resumed = ToolCallRepair.UnfinishedReservation(Context(reply), earlier);
        Assert.NotNull(resumed);

        var outcome = await new ToolCallRepair(Backend(Vios, Vf8)).RepairAsync(
            resumed, [.. earlier, LlmMessage.User(reply)], Context(reply), CancellationToken.None);

        Assert.Null(outcome.Reject);
        Assert.True(outcome.PlateVerified);
        AssertDraft(outcome.Call, expectedPlate, "2026-12-03T19:00", 120);
    }

    [Fact]
    public async Task Ambiguous_brand_name_asks_only_matching_vehicles()
    {
        const string message = "đặt bãi A tối mai 19h-21h xe Toyota";
        var outcome = await new ToolCallRepair(Backend(Camry, Vios, Vf8)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 501 }),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        Assert.Contains("51G-123.45", outcome.Reject!.ErrorMessage);
        Assert.Contains("30F-883.68", outcome.Reject.ErrorMessage);
        Assert.DoesNotContain("51K-999.88", outcome.Reject.ErrorMessage);
    }

    // QA r3: model-invented start_time and duration_minutes are removed when no user turn stated a time.
    [Fact]
    public async Task Invented_start_and_duration_are_removed_when_no_turn_stated_a_time()
    {
        List<LlmMessage> history =
        [
            .. AskedTurn("đặt chỗ ở bãi xe nhiều tầng A", ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?")),
            LlmMessage.User("xe 51G-123.45")
        ];
        var invented = new LlmToolCall("c1", "prepare_reservation", new JsonObject
        {
            ["lot_id"] = 501,
            ["plate_number"] = "51G-123.45",
            ["start_time"] = "2026-12-02T18:00",
            ["duration_minutes"] = 60
        });

        var outcome = await new ToolCallRepair(Backend(Camry, Vios)).RepairAsync(
            invented, history, Context("xe 51G-123.45"), CancellationToken.None);

        Assert.Null(outcome.Call.Arguments["start_time"]);
        Assert.Null(outcome.Call.Arguments["duration_minutes"]);
        Assert.Equal("MISSING_FIELDS", outcome.Reject?.ErrorCode);
        Assert.Contains("từ mấy giờ đến mấy giờ", outcome.Reject!.ErrorMessage);
    }

    // QA r3: lot lookups convert to prepare_reservation on booking turns unless browsing or asking travel distance.
    [Theory]
    [InlineData("get_parking_lots", "tôi muốn đặt bãi xe ngoài trời B", "prepare_reservation")]
    [InlineData("search_nearby_parking_lots", "tôi muốn đặt bãi xe ngoài trời B", "prepare_reservation")]
    [InlineData("get_parking_lots", "xem bãi xe ngoài trời B rồi đặt chỗ", "get_parking_lots")]
    [InlineData("get_parking_lots", "đi tới bãi xe ngoài trời B bao xa để đặt chỗ", "get_parking_lots")]
    public async Task Lot_lookups_convert_to_reservation_only_for_non_browse_booking_turns(string tool, string message, string expectedTool)
    {
        var outcome = await new ToolCallRepair(Backend(Camry)).RepairAsync(
            new LlmToolCall("c1", tool, []), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(expectedTool, outcome.Call.Name);
        if (expectedTool == "prepare_reservation")
            Assert.Equal(502, ToolGrounding.LotId(outcome.Call.Arguments));
    }

    [Fact]
    public async Task Follow_up_car_turn_converts_lot_lookup_to_prepare_reservation_keeping_the_earlier_lot()
    {
        var turn1Call = new LlmToolCall("c0", "prepare_reservation", new JsonObject { ["lot_id"] = 502 });
        var asked = ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?");
        List<LlmMessage> history =
        [
            LlmMessage.User("tôi muốn đặt bãi xe ngoài trời B"),
            new() { Role = LlmRole.Assistant, ToolCalls = [turn1Call] },
            LlmMessage.ToolResultFor(turn1Call, asked.ToModelPayload()),
            LlmMessage.Assistant("Bạn muốn đặt chỗ cho xe nào?"),
            LlmMessage.User("xe 51G-123.45")
        ];

        var outcome = await new ToolCallRepair(Backend(Camry, Vios)).RepairAsync(
            new LlmToolCall("c1", "get_parking_lots", []), history, Context("xe 51G-123.45"), CancellationToken.None);

        Assert.Equal("prepare_reservation", outcome.Call.Name);
        Assert.Equal(502, ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Equal("51G-123.45", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
    }

    // QA r3: an unseen guessed lot_id with no lot mentioned anywhere is dropped so BookingQuestion asks for the lot with the rest.
    [Fact]
    public async Task An_unseen_guessed_lot_id_without_a_named_lot_is_removed_and_asked_by_booking_question()
    {
        const string message = "đặt chỗ tối mai 19h-21h xe 51G-123.45";
        var outcome = await new ToolCallRepair(Backend(Camry, Vios)).RepairAsync(
            new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 502 }),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Null(ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Equal("MISSING_FIELDS", outcome.Reject?.ErrorCode);
        Assert.Contains("bãi nào", outcome.Reject!.ErrorMessage);
        Assert.Contains("xe 51G-123.45", outcome.Reject.ErrorMessage);
        Assert.Contains("19:00 03/12/2026", outcome.Reject.ErrorMessage);
    }

    private static async Task<ToolCallRepair.Outcome> Repair(IParkingBackendClient backend, string args, params string[] userTurns)
    {
        var history = new List<LlmMessage>();
        foreach (var turn in userTurns)
        {
            if (history.Count > 0) history.Add(LlmMessage.Assistant("Bạn muốn đặt chỗ cho xe nào?"));
            history.Add(LlmMessage.User(turn));
        }
        var call = new LlmToolCall("c1", "prepare_reservation", (JsonObject)JsonNode.Parse(args)!);
        return await new ToolCallRepair(backend).RepairAsync(call, history, Context(userTurns[^1]), CancellationToken.None);
    }

    private static void AssertDraft(LlmToolCall call, string plate, string start, int minutes)
    {
        var args = new ToolArguments(call.Arguments);
        Assert.Equal(501, ToolGrounding.LotId(call.Arguments));
        Assert.Equal(plate, args.GetString("plate_number"));
        Assert.Equal(start, args.GetString("start_time"));
        Assert.Equal(minutes, args.GetInt("duration_minutes"));
    }

    private static ToolContext Context(string message, GeoPoint? location = null, DateTimeOffset? now = null, string? userId = "user001") => new()
    {
        ConversationId = "test",
        UserId = userId,
        UserMessage = message,
        Location = location,
        Now = now ?? Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };
}
