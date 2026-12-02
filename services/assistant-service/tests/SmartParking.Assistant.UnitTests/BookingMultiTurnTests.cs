using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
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
    public void Reads_the_clock_ranges_Khoi_typed(string message, int? minutes) =>
        Assert.Equal(minutes, DurationMention.Find(message));

    [Theory]
    [InlineData(Turn1, "2026-12-02T17:00")]
    [InlineData("5h đến 7h tối", "2026-12-02T17:00")]
    [InlineData("8h tối đến 10h", "2026-12-02T20:00")]
    [InlineData("17g đến 21h tối nay", "2026-12-02T17:00")]
    [InlineData("từ 5g", "2026-12-03T05:00")]           // no part of day, 05:00 has passed → tomorrow
    public void Reads_the_start_with_the_end_part_of_day(string message, string expected) =>
        Assert.Equal(expected, $"{DurationMention.FindStart(message, Now):yyyy-MM-dd'T'HH:mm}");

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
        Assert.Equal(electric, ToolCallRepair.ElectricMention(message));

    [Theory]
    [InlineData("xe xăng á", true)]
    [InlineData("51g-12345", true)]
    [InlineData("từ 5g đến 7g", true)]
    [InlineData("cảm ơn", false)]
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

    private static ToolContext Context(string message) => new()
    {
        ConversationId = "test",
        UserId = "user001",
        UserMessage = message,
        Now = Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };
}
