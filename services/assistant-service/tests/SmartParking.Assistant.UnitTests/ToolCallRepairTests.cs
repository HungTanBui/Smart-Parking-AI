using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Directions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>
/// Misses of the random 100-case eval (09/10/2026, results/random_eval_v3.json): model v3 guessed lot_id from digits in the lot
/// name, then stopped when blocked. The server must recognise the lot the user named – and NEVER pick one when several share the name.
/// </summary>
public class ToolCallRepairTests
{
    private static readonly MockParkingBackendClient Backend =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private readonly ToolCallRepair _repair = new(Backend);

    [Theory]
    [InlineData("Bãi #9999999999999999999999999999")]
    [InlineData("Bãi #2147483648")]
    [InlineData("Bãi #không-phải-số")]
    public async Task Rule2_ignores_hash_ids_that_are_not_valid_integers(string keyword)
    {
        var lookups = 0;
        var backend = StubBackend.Over(Backend,
            (nameof(IParkingBackendClient.GetParkingLotAsync), _ =>
            {
                lookups++;
                return Task.FromResult<ParkingLotInfo?>(null);
            }));
        var call = Call("get_parking_lots", "{}");
        call.Arguments["area_keyword"] = keyword;

        var outcome = await new ToolCallRepair(backend).RepairAsync(call, [LlmMessage.User(keyword)], Context(keyword), CancellationToken.None);

        Assert.Same(call, outcome.Call);
        Assert.Null(outcome.Reject);
        Assert.Equal(0, lookups);
    }

    [Theory]
    [InlineData("bãi An Khang còn chỗ không", true, false)]
    [InlineData("đi tới bãi An Khang bao xa", false, false)]
    [InlineData("đi tới bãi An Khang bao xa", true, true)]
    public async Task Missing_directions_skips_backend_when_no_route_is_needed(string message, bool hasLocation, bool alreadyRouted)
    {
        var lookups = 0;
        var backend = StubBackend.Over(Backend,
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ =>
            {
                lookups++;
                return Task.FromResult<IReadOnlyList<ParkingLotInfo>>([]);
            }));
        IReadOnlyList<LlmMessage> turn = alreadyRouted
            ? [LlmMessage.User(message), new() { Role = LlmRole.Assistant, ToolCalls = [Call("get_directions", """{"lot_id":7}""")] }]
            : [LlmMessage.User(message)];

        var call = await new ToolCallRepair(backend).MissingDirectionsAsync(
            Context(message, hasLocation ? new GeoPoint(10.8512, 106.7980) : null), turn, CancellationToken.None);

        Assert.Null(call);
        Assert.Equal(0, lookups);
    }

    [Theory]
    [InlineData("3 giờ chiều mai đặt giúp mình chỗ ở Landmark 81 trong 5 tiếng cho xe 51F-654.32", "prepare_reservation", 81, 5)]
    [InlineData("giữ chỗ ở bãi Tân Hoà 2 lúc 5 giờ chiều mai, hai tiếng, xe 51K-123.45", "prepare_reservation", 2, 11)]
    [InlineData("10 giờ sáng mai đặt giúp mình chỗ ở An Khang trong 2 tiếng cho xe 51F-654.32", "prepare_reservation", 1, 7)]
    [InlineData("10 giờ sáng mai đặt giúp mình chỗ ở bãi Hoàng Quân 2 trong 4 tiếng cho xe 30A-678.90", "prepare_reservation", 123, 6)]
    [InlineData("giữ chỗ ở An Khang lúc 9 giờ sáng mai, 1 tiếng rưỡi, xe 51K-123.45", "prepare_reservation", 123456, 7)]
    [InlineData("gửi xe 3 giờ ở bãi 20k/Chiếc hết bao nhiêu tiền", "estimate_parking_fee", 20001, 9)]
    [InlineData("từ đây tới bãi Tao Đàn mất bao lâu", "get_directions", 33, 3)]
    [InlineData("giữ chỗ ở bãi 20k/Chiếc lúc 3 giờ chiều mai, hai tiếng, xe 51F-654.32", "prepare_reservation", 20000, 9)]
    public async Task Replaces_guessed_lot_id_with_the_lot_the_user_named(string message, string tool, int guessed, int expected)
    {
        var history = new List<LlmMessage> { LlmMessage.User(message) };

        var owner = message.Contains("51F-654.32") ? "user002" : "user001";   // the plate the user names is theirs
        var outcome = await _repair.RepairAsync(Call(tool, $$"""{"lot_id":{{guessed}}}"""), history, Context(message, userId: owner), CancellationToken.None);

        Assert.Null(outcome.Reject);
        Assert.Equal(expected, ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Null(ToolGrounding.Check(outcome.Call with { Arguments = new JsonObject { ["lot_id"] = expected } }, history, outcome.GroundedLotIds));
    }

    [Fact]
    public async Task Asks_back_when_several_lots_share_the_name()
    {
        // 6 lots are named "…24/24" – picking one at random reserves the wrong place.
        const string message = "gửi xe 1 tiếng ở bãi ô tô 24/24 hết bao nhiêu tiền";

        var outcome = await _repair.RepairAsync(Call("estimate_parking_fee", """{"lot_id":2424}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.AmbiguousLot, outcome.Reject?.ErrorCode);
        Assert.Contains("24/24", outcome.Reject!.ErrorMessage);
        Assert.False(ReplyGuard.LeaksInternals(outcome.Reject.ErrorMessage!));
        Assert.Contains(10, ToolGrounding.SeenLotIds([LlmMessage.ToolResultFor(outcome.Call, outcome.Reject.ToModelPayload())]));
    }

    [Theory]
    [InlineData("tính tiền ở bãi số 3 giúp mình")]                    // a bare number is not a lot name
    [InlineData("Bãi #3 (Bãi đỗ Công viên Tao Đàn) còn chỗ không, giá bao nhiêu và mở cửa mấy giờ?")]   // ID written by the user
    public async Task Leaves_call_untouched_without_a_named_lot(string message)
    {
        var call = Call("estimate_parking_fee", """{"lot_id":3,"duration_minutes":60}""");

        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Same(call, outcome.Call);
        Assert.Null(outcome.Reject);
        Assert.Null(outcome.Note);
    }

    [Fact]
    public async Task Without_a_named_lot_only_the_stated_time_is_filled_in()   // no lot named; review 02/12, C4
    {
        const string message = "đặt chỗ lúc 8 giờ sáng mai cho xe 51K-123.45";
        var call = Call("prepare_reservation", """{"lot_id":3,"plate_number":"51K-123.45"}""");

        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message, now: Friday10), CancellationToken.None);

        Assert.Null(ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Equal("51K-123.45", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
        Assert.Equal("2026-10-17T08:00", new ToolArguments(outcome.Call.Arguments).GetString("start_time"));
        Assert.Null(new ToolArguments(outcome.Call.Arguments).GetInt("duration_minutes"));
        Assert.Equal("MISSING_FIELDS", outcome.Reject?.ErrorCode);
        Assert.Contains("bãi nào", outcome.Reject!.ErrorMessage);
    }

    [Fact]
    public async Task Keeps_lot_id_that_an_earlier_lookup_returned()
    {
        var lookup = Call("get_parking_lots", """{"area_keyword":"Hoàng Quân 2"}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("bãi Hoàng Quân 2 còn chỗ không"),   // the lot the lookup returned (a lot named by the user wins over a seen one)
            LlmMessage.ToolResultFor(lookup, (JsonObject)JsonNode.Parse("""{"data":{"lots":[{"lot_id":6}]}}""")!),
            LlmMessage.User("đặt cho mình 8 giờ mai")
        };
        var call = Call("prepare_reservation", """{"lot_id":6}""");

        var outcome = await _repair.RepairAsync(call, history, Context("đặt cho mình 8 giờ mai"), CancellationToken.None);

        Assert.Equal(6, ToolGrounding.LotId(outcome.Call.Arguments));   // "8 giờ mai" now also fills start_time (review r1, R2)
    }

    // Review r1, R5 + R2: the lot the user named (An Khang) wins over the one a lookup listed, and "8 giờ mai" is not asked again
    [Fact]
    public async Task The_named_lot_wins_and_only_the_car_is_asked()
    {
        var lookup = Call("get_parking_lots", """{"area_keyword":"Hoàng Quân 2"}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("bãi An Khang còn chỗ không"),
            LlmMessage.ToolResultFor(lookup, (JsonObject)JsonNode.Parse("""{"data":{"lots":[{"lot_id":6}]}}""")!),
            LlmMessage.User("đặt cho mình 8 giờ mai")
        };
        var now = new DateTimeOffset(2026, 12, 2, 21, 0, 0, TimeSpan.FromHours(7));

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":6}"""), history, Context("đặt cho mình 8 giờ mai", now: now), CancellationToken.None);

        Assert.Equal(7, ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Equal("2026-12-03T08:00", outcome.Call.Arguments["start_time"]?.GetValue<string>());
        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        Assert.Contains("Bãi Giữ Xe An Khang", outcome.Reject!.ErrorMessage);
        Assert.DoesNotContain("từ mấy giờ", outcome.Reject.ErrorMessage);   // the start is known; only the length is still asked
        Assert.Contains("bao lâu", outcome.Reject.ErrorMessage);
    }

    [Fact]
    public async Task Turns_nearby_search_into_area_lookup_when_user_names_an_area()
    {
        const string message = "Tìm bãi giữ xe giá rẻ nhất ở quận 1";

        var outcome = await _repair.RepairAsync(Call("search_nearby_parking_lots", """{"only_available":true}"""),
            [LlmMessage.User(message)], Context(message, new GeoPoint(10.8512, 106.7980)), CancellationToken.None);

        Assert.Equal("get_parking_lots", outcome.Call.Name);
        Assert.Equal("Quận 1", outcome.Call.Arguments["area_keyword"]?.GetValue<string>());
        Assert.True(outcome.Call.Arguments["only_available"]?.GetValue<bool>());
    }

    [Theory]
    [InlineData("Bãi nào gần F-Town 1 còn chỗ?", "FPT Software F-Town 1")]
    [InlineData("gửi xe gần hồ Hoàn Kiếm", "Hồ Hoàn Kiếm")]
    public async Task Turns_nearby_search_into_landmark_lookup_when_user_names_a_landmark(string message, string landmark)
    {
        // Arrange
        var call = Call("search_nearby_parking_lots", """{"only_available":true}""");

        // Act
        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message, null), CancellationToken.None);

        // Assert
        Assert.Equal("get_parking_lots", outcome.Call.Name);
        Assert.Equal(landmark, outcome.Call.Arguments["area_keyword"]?.GetValue<string>());
        Assert.True(outcome.Call.Arguments["only_available"]?.GetValue<bool>());
    }

    [Fact]
    public async Task Keeps_nearby_search_when_the_user_means_near_themselves()
    {
        // Arrange
        const string message = "Bãi nào gần đây còn chỗ trống?";
        var call = Call("search_nearby_parking_lots", "{}");

        // Act
        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message, new GeoPoint(10.8411, 106.8099)), CancellationToken.None);

        // Assert
        Assert.Same(call, outcome.Call);
    }

    [Fact]
    public async Task Keyword_search_matches_partial_lot_names()
    {
        var lots = await Backend.GetParkingLotsAsync(CancellationToken.None);

        Assert.Contains(lots, l => l.Id == 10 && LotNameMatcher.MatchesKeyword(l, "bãi ô tô 24/24"));
        Assert.Contains(lots, l => l.Id == 3 && LotNameMatcher.MatchesKeyword(l, "Tao Đàn"));
        Assert.DoesNotContain(lots, l => l.Area!.EndsWith("Quận 10") && LotNameMatcher.MatchesKeyword(l, "Quận 1"));
    }

    [Fact]
    public async Task Lot_lookup_with_guessed_id_asks_back_when_name_is_shared()
    {
        const string message = "để xe 3 giờ ở bãi 24/24 thì trả bao nhiêu";   // eval v5, r072: lot_id 2424

        var outcome = await _repair.RepairAsync(Call("get_parking_lots", """{"lot_id":2424}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.AmbiguousLot, outcome.Reject?.ErrorCode);
    }

    [Fact]
    public async Task Lot_lookup_reads_id_from_web_ask_button_text()
    {
        // The "Ask the assistant" button sends "Bãi #28 (name)…"; model v5 put the whole phrase into area_keyword (eval r067).
        const string message = "Bãi #28 (Bãi Giữ Xe Ô Tô & Xe Gắn Máy 24/24) còn chỗ không, giá bao nhiêu và mở cửa mấy giờ?";

        var outcome = await _repair.RepairAsync(Call("get_parking_lots", """{"area_keyword":"Bãi #28 (Bãi Giữ Xe Ô Tô & Xe Gắn Máy 24/24)"}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(28, ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Null(outcome.Call.Arguments["area_keyword"]);
    }

    [Theory]
    [InlineData("để ô tô ở Hoàng Quân 2 1 tiếng rưỡi thì trả bao nhiêu", 90)]
    [InlineData("giữ chỗ lúc 3 giờ chiều mai, hai tiếng, xe 51F-654.32", 120)]
    [InlineData("gửi nửa tiếng hết bao nhiêu", 30)]
    [InlineData("gửi 1 tiếng 30 phút", 90)]
    [InlineData("gửi 45 phút", 45)]
    [InlineData("gửi 2 tiếng 30", 150)]
    [InlineData("gửi 3 tiếng 8 giờ sáng mai", 180)]   // "8 giờ" is the clock, not 8 more minutes
    [InlineData("tôi gửi từ 6 giờ chiều tới 7 giờ sáng hôm sau", 780)]
    [InlineData("gửi từ 8h đến 10h30", 150)]
    [InlineData("từ 9 giờ tối đến 2 giờ sáng", 300)]
    [InlineData("gửi xe 3 giờ ở bãi 20k/Chiếc hết bao nhiêu tiền", 180)]   // Khôi 29/10: "gửi … N giờ" is a stay
    [InlineData("giá gửi xe máy 3 giờ", 180)]
    [InlineData("gửi xe 25 giờ hết bao nhiêu", 1500)]
    [InlineData("25 giờ thì hết bao nhiêu", 1500)]
    [InlineData("gửi xe lúc 3 giờ ở bãi B", null)]                          // a clock time
    [InlineData("gửi xe 3 giờ chiều nay", null)]
    [InlineData("bãi B mở cửa mấy giờ", null)]
    [InlineData("2 tiếng hay 3 tiếng thì rẻ hơn", null)]                     // 2 durations → no guess
    public void Reads_duration_from_user_message(string message, int? minutes) =>
        Assert.Equal(minutes, DurationMention.Find(message));

    [Fact]
    public async Task Fixes_duration_the_model_misread()
    {
        const string message = "để ô tô ở Hoàng Quân 2 1 tiếng rưỡi thì trả bao nhiêu";

        var outcome = await _repair.RepairAsync(Call("estimate_parking_fee", """{"lot_id":6,"duration_minutes":150}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(90, new ToolArguments(outcome.Call.Arguments).GetInt("duration_minutes"));
        Assert.Equal(6, ToolGrounding.LotId(outcome.Call.Arguments));
    }

    [Theory]
    [InlineData("gửi 3 tiếng từ 8 giờ sáng thứ hai tới ở bãi Hoàng Quân 2 hết bao nhiêu", "2026-10-17T08:00", "2026-10-19T08:00")]   // live run 16/10
    [InlineData("8h sáng thứ hai tới", "2026-10-19T08:00", "2026-10-19T08:00")]   // already right → unchanged
    [InlineData("thứ sáu 8h", "2026-10-16T08:00", "2026-10-23T08:00")]           // today, but 08:00 has passed → next week
    [InlineData("thứ sáu 18h", "2026-10-23T18:00", "2026-10-16T18:00")]          // today, still ahead → today
    [InlineData("ngày 20/10 lúc 8h", "2026-10-20T08:00", "2026-10-20T08:00")]    // numeric date → left to the model
    public async Task Fixes_the_day_the_model_misread_keeping_its_time(string message, string given, string expected)
        => await AssertStart(message, given, expected);

    [Fact]
    public async Task A_stay_from_now_until_tomorrow_morning_overrides_the_model_duration()
    {
        var now = new DateTimeOffset(2026, 12, 2, 14, 30, 0, TimeSpan.FromHours(7));
        var args = new JsonObject { ["lot_id"] = 6, ["duration_minutes"] = 60, ["start_time"] = "2026-12-03T18:00" };

        var outcome = await _repair.RepairAsync(new LlmToolCall("call-1", "estimate_parking_fee", args),
            [LlmMessage.User("baygio den 6h sangmai")], Context("baygio den 6h sangmai", now: now), CancellationToken.None);

        Assert.Equal(928, new ToolArguments(outcome.Call.Arguments).GetInt("duration_minutes"));
        Assert.Equal("2026-12-03T18:00", new ToolArguments(outcome.Call.Arguments).GetString("start_time"));   // 3b must not run
    }

    private async Task AssertStart(string message, string given, string expected)
    {
        var now = new DateTimeOffset(2026, 10, 16, 10, 0, 0, TimeSpan.FromHours(7));   // Friday
        var args = new JsonObject { ["lot_id"] = 6, ["duration_minutes"] = 180, ["start_time"] = given };

        var outcome = await _repair.RepairAsync(new LlmToolCall("call-1", "estimate_parking_fee", args),
            [LlmMessage.User(message)], Context(message, now: now), CancellationToken.None);

        Assert.Equal(expected, new ToolArguments(outcome.Call.Arguments).GetString("start_time"));
    }

    [Theory]
    [InlineData("đặt bãi Hoàng Quân 2 3 giờ chiều mai 2 tiếng", "2026-10-17T10:00", "2026-10-17T15:00")]   // model kept its own time
    [InlineData("dat bai Hoang Quan 2 3 gio chieu mai 2 tieng", "2026-10-17T03:00", "2026-10-17T15:00")]   // no diacritics
    [InlineData("từ 8h đến 11h sáng mai", "2026-10-17T09:00", "2026-10-17T08:00")]
    [InlineData("lúc 9h sáng, 2 tiếng", "2026-10-16T07:00", "2026-10-17T09:00")]   // 09:00 today has passed, no day named → tomorrow
    [InlineData("3 giờ mai", "2026-10-17T10:00", "2026-10-17T10:00")]              // ambiguous → left for grounding to ask
    public async Task Takes_the_time_of_day_the_user_said(string message, string given, string expected)
        => await TimeRepair([message], given, 120, expected, null);

    [Theory]
    [InlineData(new[] { "đặt chỗ Hoàng Quân 2 lúc 2 giờ chiều mai", "ra lúc 5 giờ chiều" }, 60, 180)]   // review 28/11: end ≠ start
    [InlineData(new[] { "đặt chỗ Hoàng Quân 2 3 giờ mai, 2 tiếng", "chiều" }, 120, 120)]             // bare reply settles 15:00
    public async Task An_end_time_or_a_bare_part_of_day_never_moves_the_start(string[] messages, int givenMinutes, int expectedMinutes)
        => await TimeRepair(messages, "2026-10-17T10:00", givenMinutes, messages[0].Contains("2 giờ") ? "2026-10-17T14:00" : "2026-10-17T15:00", expectedMinutes);

    [Fact]
    public async Task A_reservation_without_duration_gets_the_one_the_user_said()   // live run 28/11
    {
        const string message = "đặt bãi #1 từ 8h đến 11h sáng mai cho xe 51K-123.45";
        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"51K-123.45","start_time":"2026-10-17T08:00"}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(180, new ToolArguments(outcome.Call.Arguments).GetInt("duration_minutes"));
    }

    [Theory]   // Khôi 28/11: "từ 6h chiều đến 22h tối" was drafted 17:00–21:00 (the model's start kept, the user's 4 hours added)
    [InlineData("đặt chỗ Hoàng Quân 2 từ 6h chiều đến 22h tối mai")]
    [InlineData("dat cho Hoang Quan 2 tu 6h chieu den 22h toi mai")]
    public async Task A_clock_range_sets_both_start_and_end(string message)
        => await TimeRepair([message], "2026-10-17T17:00", 180, "2026-10-17T18:00", 240);

    private async Task TimeRepair(string[] messages, string given, int givenMinutes, string expected, int? expectedMinutes)
    {
        var now = new DateTimeOffset(2026, 10, 16, 10, 0, 0, TimeSpan.FromHours(7));
        var args = new JsonObject { ["lot_id"] = 6, ["duration_minutes"] = givenMinutes, ["start_time"] = given };

        var outcome = await _repair.RepairAsync(new LlmToolCall("call-1", "estimate_parking_fee", args),
            messages.Select(LlmMessage.User).ToList(), Context(messages[^1], now: now), CancellationToken.None);

        Assert.Equal(expected, new ToolArguments(outcome.Call.Arguments).GetString("start_time"));
        if (expectedMinutes is not null)
            Assert.Equal(expectedMinutes, new ToolArguments(outcome.Call.Arguments).GetInt("duration_minutes"));
    }

    [Theory]
    [InlineData("đi tới bãi 20k/Chiếc bao xa", true, false, 9)]          // eval r098: answered "6 minutes" without calling get_directions
    [InlineData("đi tới bãi 20k/Chiếc bao xa", false, false, null)]      // no GPS → no route possible
    [InlineData("đi tới bãi 20k/Chiếc bao xa", true, true, null)]        // the model already called get_directions
    [InlineData("gửi 2 tiếng ở bãi 20k/Chiếc hết bao nhiêu", true, false, null)]   // not a route question
    [InlineData("đi tới An Khang bao xa", true, false, 7)]                 // eval v6 r023: the model only looked up the lot, then replied empty
    [InlineData("từ đây tới bãi An Khang mất bao lâu", true, false, 7)]    // eval v6 r051
    public async Task Calls_directions_when_model_answers_travel_question_without_route_data(
        string message, bool hasLocation, bool alreadyRouted, int? expectedLot)
    {
        var lookup = Call("get_parking_lots", """{"area_keyword":"20k/Chiếc"}""");
        var turn = new List<LlmMessage>
        {
            LlmMessage.User(message),
            new() { Role = LlmRole.Assistant, ToolCalls = alreadyRouted ? [Call("get_directions", """{"lot_id":9}""")] : [lookup] },
            LlmMessage.ToolResultFor(lookup, (JsonObject)JsonNode.Parse("""{"data":{"lots":[{"lot_id":9}]}}""")!)
        };

        var call = await _repair.MissingDirectionsAsync(Context(message, hasLocation ? new GeoPoint(10.8512, 106.7980) : null), turn, CancellationToken.None);

        Assert.Equal(expectedLot, call is null ? null : ToolGrounding.LotId(call.Arguments));
    }

    [Theory]
    [InlineData("xe của mình gửi ở bãi nào vậy", "find_my_car")]   // eval v6 r003/r004
    [InlineData("xe tôi đang đậu ở đâu", "find_my_car")]
    [InlineData("tài khoản tôi có những xe nào", "get_my_vehicles")]
    [InlineData("liệt kê xe đã đăng ký của tôi", "get_my_vehicles")]
    public async Task Turns_vehicle_list_into_car_lookup_when_user_asks_where_the_car_is(string message, string expected)
    {
        var outcome = await _repair.RepairAsync(Call("get_my_vehicles", "{}"), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(expected, outcome.Call.Name);
    }

    [Theory]
    [InlineData("đi tới bãi 20k/Chiếc bao xa", "get_directions")]              // eval v6 r081/r098: the model opened the map
    [InlineData("từ đây tới bãi Tao Đàn mất bao lâu", "get_directions")]
    [InlineData("dẫn đường tới bãi 20k/Chiếc", "start_navigation")]
    [InlineData("chỉ đường cho mình tới bãi 20k/Chiếc, đi mất bao lâu", "start_navigation")]   // asked to navigate → unchanged
    public async Task Turns_navigation_into_directions_when_user_only_asks_how_far(string message, string expected)
    {
        var outcome = await _repair.RepairAsync(Call("start_navigation", """{"lot_id":9}"""), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(expected, outcome.Call.Name);
    }

    [Fact]
    public async Task Estimated_directions_scale_with_distance()
    {
        var client = new SmartParking.Assistant.Infrastructure.Directions.EstimatedDirectionsClient();
        var origin = new GeoPoint(10.8512, 106.7980);

        var near = await client.GetDirectionsAsync(origin, new GeoPoint(10.8550, 106.7980), TravelMode.TwoWheeler, CancellationToken.None);
        var far = await client.GetDirectionsAsync(origin, new GeoPoint(10.7769, 106.7009), TravelMode.TwoWheeler, CancellationToken.None);

        Assert.InRange(near.Routes[0].DistanceMeters, 400, 700);          // ~0,42 km chim bay × 1,3
        Assert.True(far.Routes[0].DurationSeconds > near.Routes[0].DurationSeconds * 10);
        Assert.DoesNotContain(far.OtherModes, m => m.TravelMode == nameof(TravelMode.TwoWheeler));
    }

    [Theory]
    [InlineData("Mình chưa làm được vì bãi #81 chưa xuất hiện… Gọi get_parking_lots với area_keyword là tên bãi", true)]
    [InlineData("Bãi Tao Đàn còn 17 chỗ, 15.000đ/giờ. Liên hệ support@smartparking.local nếu cần.", false)]
    public void ReplyGuard_detects_internal_identifiers(string reply, bool leaks) =>
        Assert.Equal(leaks, ReplyGuard.LeaksInternals(reply));

    [Theory]
    [InlineData("START_IN_PAST", "Thời gian bắt đầu đã qua. Bây giờ là 09:26 26/11/2026.", "Mình chưa thực hiện được: thời gian bắt đầu đã qua")]
    [InlineData("RATE_LIMITED", "Thao tác quá nhanh. Vui lòng thử lại sau ít phút.", "thao tác quá nhanh")]
    [InlineData("X", "gọi get_parking_lots với area_keyword", "Xin lỗi, mình chưa xử lý được")]   // a leaking message is never echoed
    public void A_leaking_reply_is_replaced_by_the_reason_of_the_last_error(string code, string message, string expected) =>
        Assert.Contains(expected, ReplyGuard.SafeReply(code, message));

    // 26/11: a driver with registered cars was asked for the plate – the server knows their vehicles, so it must not ask for a plate it can look up.
    [Theory]
    [InlineData("""{"lot_id":1}""")]                               // no plate at all
    [InlineData("""{"lot_id":1,"plate_number":"59X-000.00"}""")]   // a plate the model made up
    public async Task Uses_the_only_registered_vehicle_when_no_known_plate(string args)
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng";

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", args), [LlmMessage.User(message)],
            Context(message, userId: "user002"), CancellationToken.None);

        Assert.Null(outcome.Reject);
        Assert.True(outcome.PlateVerified);
        Assert.Equal("51F-654.32", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
        Assert.Null(ToolGrounding.Check(outcome.Call, [LlmMessage.User(message)], new HashSet<int> { 1 }, outcome.PlateVerified));
    }

    [Fact]
    public async Task Accepts_an_owned_plate_the_conversation_never_showed()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng";
        var call = Call("prepare_reservation", """{"lot_id":1,"plate_number":"30a 678 90","duration_minutes":120}""");

        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message, now: Friday10), CancellationToken.None);

        AssertKeptWithTime(call, outcome, "2026-10-17T09:00", 120);
        Assert.Null(outcome.Reject);
        Assert.True(outcome.PlateVerified);
    }

    [Fact]
    public async Task A_vehicle_list_in_history_does_not_pick_a_car()
    {
        // get_my_vehicles listed both cars; the model then guessed a plate – listing is not choosing.
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng";
        var list = Call("get_my_vehicles", "{}");
        var history = new List<LlmMessage>
        {
            LlmMessage.User(message),
            LlmMessage.ToolResultFor(list, (JsonObject)JsonNode.Parse("""{"data":{"vehicles":[{"plate_number":"51K-123.45"},{"plate_number":"30A-678.90"}]}}""")!)
        };

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"99Z-999.99"}"""), history,
            Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
    }

    [Fact]
    public async Task Picks_the_registered_car_the_user_named_when_the_model_drops_the_plate()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng cho xe 30a 678 90";

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), [LlmMessage.User(message)],
            Context(message), CancellationToken.None);

        Assert.Null(outcome.Reject);
        Assert.Equal("30A-678.90", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
    }

    [Fact]
    public async Task A_vehicle_service_failure_says_try_later_instead_of_asking_for_a_plate()
    {
        // 26/11: the Gateway rate limit (400) on GET api/vehicles turned the whole chat turn into a 500.
        var repair = new ToolCallRepair(VehiclesFail.Create());
        var call = Call("prepare_reservation", """{"lot_id":1}""");

        var outcome = await repair.RepairAsync(call, [LlmMessage.User("đặt chỗ ở bãi #1")], Context("đặt chỗ ở bãi #1"), CancellationToken.None);

        Assert.Equal(ToolCallRepair.VehiclesUnavailable, outcome.Reject?.ErrorCode);
        Assert.DoesNotContain("biển số", outcome.Reject!.ErrorMessage);
        Assert.False(ReplyGuard.LeaksInternals(outcome.Reject.ErrorMessage!));
    }

    // 26/11: the model passed a fragment ("51") that appears in a lot list, so it counted as "seen" and the user got "không thấy xe".
    [Fact]
    public async Task A_plate_fragment_seen_in_a_tool_result_is_replaced_by_the_registered_car()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng";
        var lots = Call("get_parking_lots", "{}");
        var history = new List<LlmMessage>
        {
            LlmMessage.User(message),
            LlmMessage.ToolResultFor(lots, (JsonObject)JsonNode.Parse("""{"data":{"lots":[{"lot_id":1,"address":"51 Nguyễn Huệ"}]}}""")!)
        };

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"51"}"""), history,
            Context(message, userId: "user002"), CancellationToken.None);

        Assert.Null(outcome.Reject);
        Assert.True(outcome.PlateVerified);
        Assert.Equal("51F-654.32", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
    }

    [Fact]
    public async Task A_full_unregistered_plate_the_user_typed_is_left_for_the_tool_to_explain()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng cho xe 88A-111.11";
        var call = Call("prepare_reservation", """{"lot_id":1,"plate_number":"88A-111.11","duration_minutes":120}""");

        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message, now: Friday10, userId: "user002"), CancellationToken.None);

        AssertKeptWithTime(call, outcome, "2026-10-17T09:00", 120);
        Assert.Null(outcome.Reject);
        Assert.False(outcome.PlateVerified);
        Assert.Null(ToolGrounding.Check(call, [LlmMessage.User(message)], new HashSet<int> { 1 }));   // the tool runs → VEHICLE_NOT_OWNED with the list
    }

    [Theory]
    [InlineData("đặt chỗ ở bãi #1 lúc 9 giờ mai trong 2 tiếng cho xe 88A-111.11", """{"lot_id":1,"duration_minutes":120}""", "88A-111.11", false)]                 // model dropped it
    [InlineData("đặt chỗ ở bãi #1 lúc 9 giờ mai trong 2 tiếng cho xe 30a 678 90", """{"lot_id":1,"plate_number":"51K-123.45","duration_minutes":120}""", "30A-678.90", true)]   // model swapped it
    public async Task The_plate_typed_in_this_message_wins_over_the_model(string message, string args, string expected, bool verified)
    {
        var outcome = await _repair.RepairAsync(Call("prepare_reservation", args), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Null(outcome.Reject);
        Assert.Equal(verified, outcome.PlateVerified);
        Assert.Equal(expected, new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
    }

    [Fact]
    public async Task An_earlier_unregistered_plate_does_not_override_the_car_picked_from_the_list()
    {
        // Turn 1 named 88A (not registered) and got the list; turn 2 picks the Vios by name, the model passes its plate.
        var history = new List<LlmMessage> { LlmMessage.User("đặt bãi #1 mai 9 giờ cho xe 88A-111.11"), LlmMessage.User("xe Vios") };
        var call = Call("prepare_reservation", """{"lot_id":1,"plate_number":"30A-678.90"}""");

        var outcome = await _repair.RepairAsync(call, history, Context("xe Vios"), CancellationToken.None);

        Assert.Same(call, outcome.Call);
        Assert.True(outcome.PlateVerified);
    }

    // Staff review 26/11: "đặt cho xe 99X-999.99" then "ok đặt đi" booked the user's only car, which they never named.
    [Fact]
    public async Task An_earlier_unregistered_plate_is_never_swapped_for_the_only_car()
    {
        var history = new List<LlmMessage> { LlmMessage.User("đặt bãi #1 mai 9 giờ cho xe 99X-999.99"), LlmMessage.User("ok đặt đi") };

        var first = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), history, Context("ok đặt đi", userId: "user002"), CancellationToken.None);
        Assert.Equal("99X-999.99", new ToolArguments(first.Call.Arguments).GetString("plate_number"));   // the tool answers VEHICLE_NOT_OWNED
        Assert.False(first.PlateVerified);

        // Once refused with the list, an answer without a plate asks again instead of picking the car.
        history.Insert(1, LlmMessage.ToolResultFor(first.Call, ToolResult.Error("VEHICLE_NOT_OWNED", "…").ToModelPayload()));
        var second = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), history, Context("ok đặt đi", userId: "user002"), CancellationToken.None);
        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, second.Reject?.ErrorCode);
    }

    // N-36 (live 03/12, D-CM-05, A-CM-12): "sang bãi … đi" after a draft – the model listed the cars and asked which one again.
    [Theory]
    [InlineData("sang bãi An Khang đi")]
    [InlineData("đổi qua bãi An Khang, 8h đến 10h tối mai")]
    [InlineData("à thôi bãi An Khang")]            // D-CM-04: "thôi" with a lot is a move, not a drop
    [InlineData("khoan, đổi qua bãi An Khang")]    // D-CM-03
    public async Task Moving_the_draft_to_another_lot_redrafts_instead_of_listing_the_cars(string message)
    {
        var draft = Call("prepare_reservation", """{"lot_id":3,"plate_number":"51K-123.45","start_time":"2026-12-04T19:00","duration_minutes":120}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("đặt bãi Tao Đàn tối mai 19h-21h xe 51K-123.45"),
            LlmMessage.ToolResultFor(draft, (JsonObject)JsonNode.Parse("""{"success":true}""")!),
            LlmMessage.User(message)
        };

        var outcome = await _repair.RepairAsync(Call("get_my_vehicles", "{}"), history, Context(message), CancellationToken.None);

        Assert.Equal("prepare_reservation", outcome.Call.Name);
        Assert.Equal(7, ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Equal("51K-123.45", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
        Assert.NotEqual(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
    }

    // Review N-35: "xe Vios" answered the car question (no plate typed), the draft then lacked the time – "8h nhé" keeps the Vios.
    [Fact]
    public async Task A_car_the_user_chose_by_name_is_kept_after_the_car_question()
    {
        var asked = Call("prepare_reservation", """{"lot_id":1}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("đặt bãi #1 mai"),
            LlmMessage.ToolResultFor(asked, ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "…").ToModelPayload()),
            LlmMessage.User("xe Vios"),
            LlmMessage.User("8h nhé")
        };
        var slots = new TaskSlots { Flow = TaskFlow.Reservation, Turn = 3, Plate = new Slot<string>("30A-678.90", SlotSource.User, 2), PlateVerified = true };

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"30A-678.90"}"""), history, Context("8h nhé"),
            CancellationToken.None, slots);

        Assert.NotEqual(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        Assert.Equal("30A-678.90", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
        Assert.True(outcome.PlateVerified);
    }

    // D-TP-03 (live 03/12): a misspelt booking ("mik mun dac cho") the slots read as one – listing the cars is not the answer.
    [Theory]
    [InlineData("mik mun dac cho bai Tao Dan sang mai 8g", "prepare_reservation")]
    [InlineData("tôi có những xe nào", "get_my_vehicles")]
    public async Task Vehicle_listing_during_a_booking_in_the_slots_becomes_the_draft(string message, string expected)
    {
        var slots = new TaskSlots { Flow = TaskFlow.Reservation, Turn = 1, LotId = new Slot<int>(3, SlotSource.User, 1) };

        var outcome = await _repair.RepairAsync(Call("get_my_vehicles", "{}"), [LlmMessage.User(message)], Context(message), CancellationToken.None, slots);

        Assert.Equal(expected, outcome.Call.Name);
    }

    // D-CM-04 (live 03/12): "thôi đặt lại bãi …" after a draft – the model listed the bookings instead of moving the draft.
    [Theory]
    [InlineData("thôi đặt lại bãi An Khang", "prepare_reservation")]
    [InlineData("lịch đặt của tôi", "get_my_reservations")]
    public async Task Moving_the_draft_is_not_a_bookings_lookup(string message, string expected)
    {
        var draft = Call("prepare_reservation", """{"lot_id":3,"plate_number":"51K-123.45","start_time":"2026-12-04T19:00","duration_minutes":120}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("đặt bãi Tao Đàn tối mai 19h-21h xe 51K-123.45"),
            LlmMessage.ToolResultFor(draft, (JsonObject)JsonNode.Parse("""{"success":true}""")!),
            LlmMessage.User(message)
        };

        var outcome = await _repair.RepairAsync(Call("get_my_reservations", """{"scope":"upcoming"}"""), history, Context(message), CancellationToken.None);

        Assert.Equal(expected, outcome.Call.Name);
        if (expected == "prepare_reservation") Assert.Equal(7, ToolGrounding.LotId(outcome.Call.Arguments));
    }

    [Fact]
    public async Task Rebooking_a_lot_without_a_draft_keeps_the_bookings_lookup()
    {
        const string message = "thôi đặt lại bãi An Khang";
        var outcome = await _repair.RepairAsync(Call("get_my_reservations", """{"scope":"all"}"""), [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal("get_my_reservations", outcome.Call.Name);
    }

    // N-35 (live 03/12, D-CM-03): after "which car?" the user answered only the time; the model picked a car from the list itself.
    [Theory]
    [InlineData("8 giờ nhé")]
    [InlineData("bãi #1")]
    [InlineData("à khoan, bãi #1 thôi")]   // A-CM-06: "khoan" matches CancelRegex, the car question is still open
    public async Task A_car_the_model_picked_after_the_car_question_is_asked_again(string answer)
    {
        var asked = Call("prepare_reservation", """{"lot_id":1}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("đặt bãi #1 mai 9 giờ"),
            LlmMessage.ToolResultFor(asked, ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "…").ToModelPayload()),
            LlmMessage.User(answer)
        };

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"30A-678.90"}"""), history, Context(answer), CancellationToken.None);

        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        Assert.False(outcome.PlateVerified);
    }

    [Theory]
    [InlineData("cho xe 51K-123.45 nhé", "51K-123.45")]
    [InlineData("xe 51g12345", "51g12345")]
    [InlineData("xe máy 59X1 234.56", "59X1 234.56")]
    [InlineData("bãi 24/24 ở 51 Nguyễn Huệ, mai 9 giờ", null)]
    [InlineData("gọi 0901234567", null)]
    [InlineData("mã RES-20261104-000001", null)]
    [InlineData("ngày 26/11/2026 lúc 09:00", null)]
    public void Finds_plates_in_text_but_not_phone_numbers_or_addresses(string text, string? expected) =>
        Assert.Equal(expected, PlateNumber.FindIn(text).LastOrDefault());

    [Fact]
    public async Task A_rate_limited_vehicle_lookup_reports_that_reason()
    {
        var repair = new ToolCallRepair(VehiclesFail.Create(new BackendRejectedException("RATE_LIMITED", "Thao tác quá nhanh. Vui lòng thử lại sau ít phút.")));

        var outcome = await repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), [LlmMessage.User("đặt chỗ ở bãi #1")],
            Context("đặt chỗ ở bãi #1"), CancellationToken.None);

        Assert.Equal("RATE_LIMITED", outcome.Reject?.ErrorCode);
        Assert.Contains("Thao tác quá nhanh", outcome.Reject!.ErrorMessage);
    }

    /// <summary>A backend whose Vehicle service refuses every call.</summary>
    public class VehiclesFail : System.Reflection.DispatchProxy
    {
        private Exception _error = new HttpRequestException("503 (Service Unavailable)");

        public static IParkingBackendClient Create(Exception? error = null)
        {
            var proxy = Create<IParkingBackendClient, VehiclesFail>();
            if (error is not null) ((VehiclesFail)(object)proxy)._error = error;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(IParkingBackendClient.GetUserVehiclesAsync)
                ? Task.FromException<IReadOnlyList<VehicleInfo>>(_error)
                : throw new NotSupportedException(method?.Name);
    }

    [Fact]
    public async Task Asks_which_vehicle_when_the_user_has_several()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng";
        var call = Call("prepare_reservation", """{"lot_id":1}""");

        var outcome = await _repair.RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, outcome.Reject?.ErrorCode);
        Assert.Contains("51K-123.45", outcome.Reject!.ErrorMessage);
        Assert.Contains("30A-678.90", outcome.Reject.ErrorMessage);
        Assert.False(ReplyGuard.LeaksInternals(outcome.Reject.ErrorMessage!));

        // The user picks one listed plate → the next call is grounded by that tool result.
        var history = new List<LlmMessage> { LlmMessage.User(message), LlmMessage.ToolResultFor(call, outcome.Reject.ToModelPayload()), LlmMessage.User("xe Vios") };
        var next = Call("prepare_reservation", """{"lot_id":1,"plate_number":"30A-678.90"}""");
        Assert.Null(ToolGrounding.Check(next, history, new HashSet<int> { 1 }));
    }

    [Fact]
    public async Task Tells_a_user_without_vehicles_to_register_one()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng";

        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), [LlmMessage.User(message)],
            Context(message, userId: "user-without-cars"), CancellationToken.None);

        Assert.Equal(ToolCallRepair.NoRegisteredVehicle, outcome.Reject?.ErrorCode);
        Assert.Contains("Xe của tôi", outcome.Reject!.ErrorMessage);
    }

    private static readonly DateTimeOffset Friday10 = new(2026, 10, 16, 10, 0, 0, TimeSpan.FromHours(7));

    /// <summary>Lot and plate untouched; only the time the message states is filled in (the model left it out).</summary>
    private static void AssertKeptWithTime(LlmToolCall call, ToolCallRepair.Outcome outcome, string start, int? minutes)
    {
        var args = new ToolArguments(outcome.Call.Arguments);
        Assert.Equal(ToolGrounding.LotId(call.Arguments), ToolGrounding.LotId(outcome.Call.Arguments));
        Assert.Equal(call.Arguments["plate_number"]?.ToString(), args.GetString("plate_number"));
        Assert.Equal(start, args.GetString("start_time"));
        Assert.Equal(minutes, args.GetInt("duration_minutes"));
    }

    private static LlmToolCall Call(string name, string args) => new("call-1", name, (JsonObject)JsonNode.Parse(args)!);

    [Fact]
    public async Task A_plate_one_character_off_a_registered_car_is_asked_back()   // plan 27/11, GĐ 3
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng cho xe 51K-123.46";
        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"51K-123.46"}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.PlateDidYouMean, outcome.Reject?.ErrorCode);
        Assert.Contains("Ý bạn là **51K-123.45**?", outcome.Reject!.ErrorMessage);
    }

    [Fact]
    public async Task A_plate_one_character_off_does_not_echo_the_typed_plate()
    {
        const string message = "đặt chỗ ở bãi #1 lúc 9 giờ sáng mai trong 2 tiếng cho xe 51K-123.46";
        var outcome = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":1,"plate_number":"51K-123.46"}"""),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal(ToolCallRepair.PlateDidYouMean, outcome.Reject?.ErrorCode);
        Assert.DoesNotContain("51K-123.46", outcome.Reject!.ErrorMessage);
        Assert.Contains("51K-123.45", outcome.Reject.ErrorMessage);
    }

    [Theory]
    [InlineData("vé tháng của mình còn hạn không", "get_my_monthly_passes")]
    [InlineData("tôi có vé tháng không", "get_my_monthly_passes")]
    [InlineData("số dư ví của tôi", "get_my_account")]
    public async Task An_account_lookup_about_a_monthly_pass_reads_the_passes(string message, string expected)
    {
        var outcome = await _repair.RepairAsync(Call("get_my_account", "{}"), [LlmMessage.User(message)], Context(message), CancellationToken.None);
        Assert.Equal(expected, outcome.Call.Name);
    }

    private static ToolContext Context(string message, GeoPoint? location = null, DateTimeOffset? now = null, string userId = "user001") => new()
    {
        ConversationId = "test",
        UserId = userId,
        UserMessage = message,
        Location = location,
        Now = now ?? DateTimeOffset.Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };

    [Fact]
    public async Task Area_and_landmark_repairs_omit_only_available_when_absent_and_area_wins_over_landmark()
    {
        var areaOnly = await _repair.RepairAsync(Call("search_nearby_parking_lots", "{}"),
            [LlmMessage.User("bãi ở Quận 1")], Context("bãi ở Quận 1"), CancellationToken.None);
        Assert.Equal("get_parking_lots", areaOnly.Call.Name);
        Assert.Null(areaOnly.Call.Arguments["only_available"]);

        var landmarkOnly = await _repair.RepairAsync(Call("search_nearby_parking_lots", "{}"),
            [LlmMessage.User("gần F-Town 1")], Context("gần F-Town 1"), CancellationToken.None);
        Assert.Equal("FPT Software F-Town 1", landmarkOnly.Call.Arguments["area_keyword"]?.GetValue<string>());
        Assert.Null(landmarkOnly.Call.Arguments["only_available"]);

        // Message names both an area ("Quận 1") and a landmark ("Chợ Bến Thành") → Rule 1 (area) wins
        var both = await _repair.RepairAsync(Call("search_nearby_parking_lots", "{}"),
            [LlmMessage.User("bãi gần Chợ Bến Thành ở Quận 1")], Context("bãi gần Chợ Bến Thành ở Quận 1"), CancellationToken.None);
        Assert.Equal("Quận 1", both.Call.Arguments["area_keyword"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("xe đang ở tầng nào?", true)]
    [InlineData("vị trí xe của mình", true)]
    [InlineData("tìm xe giúp tôi", true)]
    [InlineData("chỗ nào gửi xe?", true)]
    public void Asks_where_car_is_covers_null_and_every_phrase(string? message, bool expected) =>
        Assert.Equal(expected, ToolCallRepair.AsksWhereCarIs(message));

    [Fact]
    public async Task Chains_navigation_repair_and_day_and_duration_repairs_with_lot_id_repair()
    {
        var now = new DateTimeOffset(2026, 10, 16, 10, 0, 0, TimeSpan.FromHours(7));
        const string navMsg = "đi tới bãi An Khang bao xa";
        var navOutcome = await _repair.RepairAsync(Call("start_navigation", """{"lot_id":999}"""),
            [LlmMessage.User(navMsg)], Context(navMsg, now: now), CancellationToken.None);
        Assert.Equal("get_directions", navOutcome.Call.Name);
        Assert.Equal(7, ToolGrounding.LotId(navOutcome.Call.Arguments));
        Assert.Contains("start_navigation → get_directions", navOutcome.Note);
        Assert.Contains("lot_id 999 → 7", navOutcome.Note);

        // Exact boundary wanted == context.Now on "thứ sáu 10h" shifts +7 days; combined with duration & lot_id repair
        const string resMsg = "đặt bãi An Khang thứ sáu 10h trong 1 tiếng rưỡi cho xe 51K-123.45";
        var resOutcome = await _repair.RepairAsync(
            Call("prepare_reservation", """{"lot_id":999,"plate_number":"51K-123.45","start_time":"2026-10-16T10:00","duration_minutes":120}"""),
            [LlmMessage.User(resMsg)], Context(resMsg, now: now), CancellationToken.None);
        Assert.Equal(7, ToolGrounding.LotId(resOutcome.Call.Arguments));
        Assert.Equal(90, new ToolArguments(resOutcome.Call.Arguments).GetInt("duration_minutes"));
        Assert.Equal("2026-10-23T10:00", new ToolArguments(resOutcome.Call.Arguments).GetString("start_time"));
        Assert.True(resOutcome.PlateVerified);
    }

    [Fact]
    public async Task Rule2_ignores_unknown_hash_id_and_existing_lot_id_and_non_lot_tools_skip_rule4()
    {
        var unknownHash = Call("get_parking_lots", """{"area_keyword":"Bãi #999999"}""");
        Assert.Same(unknownHash, (await _repair.RepairAsync(unknownHash, [LlmMessage.User("Bãi #999999")], Context("Bãi #999999"), CancellationToken.None)).Call);

        var hasId = Call("get_parking_lots", """{"lot_id":7,"area_keyword":"Bãi #1"}""");
        Assert.Same(hasId, (await _repair.RepairAsync(hasId, [LlmMessage.User("Bãi #1")], Context("Bãi #1"), CancellationToken.None)).Call);

        var nonLot = Call("find_my_car", """{"lot_id":999}""");
        Assert.Same(nonLot, (await _repair.RepairAsync(nonLot, [LlmMessage.User("An Khang")], Context("An Khang"), CancellationToken.None)).Call);
    }

    [Fact]
    public async Task Rule3c_handles_guest_earlier_registered_plate_blank_vehicle_model_and_propagates_session_and_cancel()
    {
        // Guest skips Rule 3c
        var guestCall = Call("prepare_reservation", """{"lot_id":7}""");
        var guestCtx = new ToolContext { ConversationId = "c1", UserId = null, UserMessage = "An Khang", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5) };
        var guestOutcome = await _repair.RepairAsync(guestCall, [LlmMessage.User("An Khang")], guestCtx, CancellationToken.None);
        Assert.False(guestOutcome.PlateVerified);

        // Multi-car user typed registered plate on an earlier turn → reused on follow-up when model drops plate
        var history = new List<LlmMessage> { LlmMessage.User("xe 30A-678.90 của mình"), LlmMessage.Assistant("Bạn muốn đặt ở đâu?"), LlmMessage.User("bãi An Khang") };
        var reused = await _repair.RepairAsync(Call("prepare_reservation", """{"lot_id":999}"""), history, Context("bãi An Khang"), CancellationToken.None);
        Assert.Equal("30A-678.90", new ToolArguments(reused.Call.Arguments).GetString("plate_number"));
        Assert.Equal(7, ToolGrounding.LotId(reused.Call.Arguments));
        Assert.True(reused.PlateVerified);

        // Describe(VehicleInfo) with empty brand & model renders bare plates
        var plainVehicles = StubBackend.Over(Backend,
            (nameof(IParkingBackendClient.GetUserVehiclesAsync), _ => Task.FromResult<IReadOnlyList<VehicleInfo>>(
            [
                new("51K-111.11", "car", "", "", "", false),
                new("51K-222.22", "car", "", "", "", false)
            ])));
        var multi = await new ToolCallRepair(plainVehicles).RepairAsync(
            Call("prepare_reservation", """{"lot_id":1}"""), [LlmMessage.User("đặt bãi #1")], Context("đặt bãi #1"), CancellationToken.None);
        Assert.Equal(ToolCallRepair.VehicleChoiceNeeded, multi.Reject?.ErrorCode);
        Assert.Contains("51K-111.11 hay 51K-222.22?", multi.Reject!.ErrorMessage);

        // BackendSessionExpiredException and OperationCanceledException propagate
        await Assert.ThrowsAsync<BackendSessionExpiredException>(() =>
            new ToolCallRepair(VehiclesFail.Create(new BackendSessionExpiredException()))
                .RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), [LlmMessage.User("đặt bãi #1")], Context("đặt bãi #1"), CancellationToken.None));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new ToolCallRepair(VehiclesFail.Create(new OperationCanceledException()))
                .RepairAsync(Call("prepare_reservation", """{"lot_id":1}"""), [LlmMessage.User("đặt bãi #1")], Context("đặt bãi #1"), CancellationToken.None));
    }

    [Fact]
    public async Task Ask_which_lot_orders_by_gps_and_caps_at_four_and_respects_hash_id_boundary()
    {
        const string msg = "gửi xe 1 tiếng ở bãi 24/24";
        var outcome = await _repair.RepairAsync(Call("estimate_parking_fee", """{"lot_id":2424}"""),
            [LlmMessage.User(msg)], Context(msg, new GeoPoint(10.87, 106.81)), CancellationToken.None);

        Assert.Equal(ToolCallRepair.AmbiguousLot, outcome.Reject?.ErrorCode);
        Assert.Contains("km)", outcome.Reject!.ErrorMessage);
        // The seeded lots whose name is exactly "24/24" (the others carry extra words, a lower match)
        Assert.Equal(3, outcome.Reject.ToModelPayload()["data"]!["candidates"]!.AsArray().Count);

        // Six lots share the name: the list is ordered by GPS distance and capped at four
        ParkingLotInfo Named(int id, double lat) =>
            new(id, $"lot-{id}", "Bãi xe 24/24", "TP.HCM", lat, 106.81, 30, 9, 20000, 50000, "24/7", true, false, false, false);
        var sixLots = StubBackend.Over(Backend,
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>(
                [Named(1, 10.95), Named(2, 10.94), Named(3, 10.93), Named(4, 10.92), Named(5, 10.91), Named(6, 10.90)])));
        var capped = await new ToolCallRepair(sixLots).RepairAsync(Call("estimate_parking_fee", """{"lot_id":2424}"""),
            [LlmMessage.User(msg)], Context(msg, new GeoPoint(10.87, 106.81)), CancellationToken.None);
        Assert.Equal([6, 5, 4, 3], capped.Reject!.ToModelPayload()["data"]!["candidates"]!.AsArray()
            .Select(c => c!["lot_id"]!.GetValue<int>()));

        // "#30" in user text does not ground lot_id=3
        var hashBoundary = await _repair.RepairAsync(Call("estimate_parking_fee", """{"lot_id":3}"""),
            [LlmMessage.User("bãi #30 An Khang")], Context("bãi #30 An Khang"), CancellationToken.None);
        Assert.Equal(7, ToolGrounding.LotId(hashBoundary.Call.Arguments));
    }
}
