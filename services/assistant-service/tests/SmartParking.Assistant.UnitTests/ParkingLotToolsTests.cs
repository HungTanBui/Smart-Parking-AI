using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Knowledge;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

public class ParkingLotToolsTests
{
    private static MockParkingBackendClient NewMock() =>
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static IOptions<AssistantOptions> Opts(bool extended = false) =>
        Options.Create(new AssistantOptions { ExtendedTools = extended, DefaultSearchRadiusKm = 5, MaxSearchRadiusKm = 20 });

    private static ToolArguments Args(string json) => new((JsonObject)JsonNode.Parse(json)!);

    private static ToolContext Context(GeoPoint? location = null, string? userId = null, string? message = null, DateTimeOffset? now = null) => new()
    {
        ConversationId = "c1",
        UserId = userId,
        Location = location,
        UserMessage = message,
        Now = now ?? new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.FromHours(7)),
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };

    private static ParkingLotInfo MakeLot(int id, string name, double lat = 10.77, double lng = 106.70, int spots = 10, decimal rate = 20_000,
        decimal overnight = 50_000, bool open = true, bool ev = false, bool covered = false, bool elevator = false) =>
        new(id, $"code-{id}", name, "1 Đường X", lat, lng, 50, spots, rate, overnight, "24/7", open, ev, covered, elevator)
        {
            Area = "TP.HCM – Quận 1"
        };

    // ── LotView ──

    [Fact]
    public void Lot_view_formats_unknown_spots_amenities_free_lot_and_details()
    {
        var unknown = MakeLot(1, "Bãi A", rate: 0, overnight: 0, ev: true, covered: true, elevator: true) with
        {
            SpotsUnknown = true,
            FreeChargingSlots = 3,
            Rating = 4.5,
            ReviewCount = 12,
            Rules = "Cấm hút thuốc",
            Floors = [new FloorAvailability("Tầng 1", 5, 20)],
            MonthlyPlans = [new MonthlyPlan("random", 1_000_000, 4), new MonthlyPlan("reserved_24_7", 1_500_000, 2)]
        };

        var view = LotView.From(unknown, 1.26).WithDetails(unknown);

        Assert.Equal(1.3, view.DistanceKm);
        Assert.Null(view.AvailableSpots);
        Assert.Null(view.TotalCapacity);
        Assert.Null(view.IsFull);
        Assert.Contains("KHÔNG nêu số chỗ", view.SpotsNote);
        Assert.Equal("miễn phí", view.HourlyRate);
        Assert.Equal("miễn phí", view.OvernightRate);
        Assert.Equal(["có mái che", "sạc xe điện, còn 3 ô sạc trống", "gần thang máy"], view.Amenities);
        Assert.Contains("4.5/5 (12 đánh giá", view.Rating);
        Assert.Equal("Cấm hút thuốc", view.Rules);
        Assert.NotNull(view.Floors);
        Assert.NotNull(view.MonthlyPlans);

        var paidNoNight = MakeLot(2, "Bãi B", rate: 15_000, overnight: 0, ev: true) with { Rating = null };
        var simple = LotView.From(paidNoNight).WithDetails(paidNoNight);
        Assert.Equal("15.000đ/giờ", simple.HourlyRate);
        Assert.Equal("không mở qua đêm", simple.OvernightRate);
        Assert.Equal(["sạc xe điện"], simple.Amenities);
        Assert.Equal("chưa có đánh giá", simple.Rating);
        Assert.Null(simple.Floors);
        Assert.Null(simple.MonthlyPlans);
    }

    // ── SearchNearbyParkingLotsTool ──

    [Fact]
    public async Task Search_nearby_requires_location()
    {
        var tool = new SearchNearbyParkingLotsTool(NewMock(), Opts());

        var result = await tool.InvokeAsync(Args("{}"), Context(location: null), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("LOCATION_UNAVAILABLE", result.ErrorCode);
    }

    [Fact]
    public async Task Search_nearby_clamps_radius_applies_all_filters_sorts_and_caps_at_five()
    {
        var tool = new SearchNearbyParkingLotsTool(NewMock(), Opts(extended: true));
        var tnp = new GeoPoint(10.8583, 106.7985);

        var minClamped = (await tool.InvokeAsync(Args("""{"radius_km":0.1}"""), Context(tnp), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(0.5, minClamped["radius_km"]!.GetValue<double>());

        var maxClamped = (await tool.InvokeAsync(Args("""{"radius_km":100}"""), Context(tnp), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(20.0, maxClamped["radius_km"]!.GetValue<double>());
        Assert.True(maxClamped["lots"]!.AsArray().Count <= 5);
        Assert.True(maxClamped["more_results_not_shown"]!.GetValue<int>() > 0);

        var filtered = (await tool.InvokeAsync(
            Args("""{"radius_km":20,"only_available":true,"require_ev_charging":true,"require_covered":true,"min_available_spots":10,"max_hourly_rate":25000,"sort_by":"price"}"""),
            Context(tnp), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.True(filtered["excluded_by_user_filters"]!.GetValue<int>() > 0);
        Assert.All(filtered["lots"]!.AsArray(), l =>
        {
            Assert.True(l!["available_spots"]!.GetValue<int>() >= 10);
            Assert.Contains("có mái che", l["amenities"]!.AsArray().Select(a => a!.GetValue<string>()));
        });
    }

    [Fact]
    public async Task Search_nearby_with_no_matches_handles_few_lots_and_many_lots()
    {
        var farOrigin = new GeoPoint(0, 0);
        var fewLotsBackend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([MakeLot(1, "Bãi A"), MakeLot(2, "Bãi B")])),
            (nameof(IParkingBackendClient.SearchNearbyLotsAsync), args => (double)args![1]! < 100
                ? Task.FromResult<IReadOnlyList<NearbyLot>>([])
                : Task.FromResult<IReadOnlyList<NearbyLot>>([new NearbyLot(MakeLot(1, "Bãi A"), 1500), new NearbyLot(MakeLot(2, "Bãi B"), 1600)])));

        var fewResult = (await new SearchNearbyParkingLotsTool(fewLotsBackend, Opts()).InvokeAsync(Args("{}"), Context(farOrigin), CancellationToken.None))
            .ToModelPayload()["data"]!;
        Assert.Equal(0, fewResult["total_lots_in_radius"]!.GetValue<int>());
        Assert.Equal(0, fewResult["bookable_for_cars_in_radius"]!.GetValue<int>());
        Assert.Contains(FewLots.OnlyLotsNote, fewResult["note"]!.GetValue<string>());
        Assert.Equal(2, fewResult["lots"]!.AsArray().Count);

        var manyResult = (await new SearchNearbyParkingLotsTool(NewMock(), Opts()).InvokeAsync(Args("{}"), Context(farOrigin), CancellationToken.None))
            .ToModelPayload()["data"]!;
        Assert.Contains("mở rộng bán kính", manyResult["note"]!.GetValue<string>());
        Assert.Empty(manyResult["lots"]!.AsArray());
    }

    // ── GetParkingLotsTool ──

    [Fact]
    public async Task Get_parking_lots_by_id_handles_missing_and_gps_distance_note()
    {
        var tool = new GetParkingLotsTool(NewMock(), Opts());

        var missing = await tool.InvokeAsync(Args("""{"lot_id":987654}"""), Context(), CancellationToken.None);
        Assert.False(missing.Success);
        Assert.Equal("LOT_NOT_FOUND", missing.ErrorCode);

        var withoutGps = (await tool.InvokeAsync(Args("""{"lot_id":1}"""), Context(location: null), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Null(withoutGps["lots"]![0]!["distance_km"]);
        Assert.Contains("KHÔNG có khoảng cách", withoutGps["distance_note"]!.GetValue<string>());

        var withGps = (await tool.InvokeAsync(Args("""{"lot_id":1}"""), Context(location: new GeoPoint(10.77, 106.70)), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.NotNull(withGps["lots"]![0]!["distance_km"]);
        Assert.Null(withGps["distance_note"]);
    }

    [Fact]
    public async Task Get_parking_lots_without_keyword_caps_at_ten_and_sorts_by_distance_or_rating()
    {
        var tool = new GetParkingLotsTool(NewMock(), Opts(extended: true));

        var noGps = (await tool.InvokeAsync(Args("{}"), Context(location: null), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(10, noGps["lots"]!.AsArray().Count);
        Assert.Contains("Danh sách dài", noGps["note"]!.GetValue<string>());

        var withGps = (await tool.InvokeAsync(Args("""{"sort_by":"available_spots"}"""), Context(new GeoPoint(10.77, 106.70)), CancellationToken.None))
            .ToModelPayload()["data"]!;
        var spots = withGps["lots"]!.AsArray().Select(l => l!["available_spots"]!.GetValue<int>()).ToList();
        Assert.Equal(spots.OrderDescending().ToList(), spots);
    }

    [Fact]
    public async Task Get_parking_lots_unknown_keyword_returns_few_lots_hint_when_few_lots_exist()
    {
        var fewBackend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([MakeLot(1, "Bãi A") with { Area = null }])));
        var tool = new GetParkingLotsTool(fewBackend, Opts());

        var data = (await tool.InvokeAsync(Args("""{"area_keyword":"không có đâu"}"""), Context(), CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Equal(0, data["total"]!.GetValue<int>());
        Assert.Contains("Hiện hệ thống mới có Bãi A.", data["note"]!.GetValue<string>());
        Assert.Null(data["available_areas"]);
        Assert.Null(FewLots.Hint([]));
        Assert.Null(await FewLots.AllWhenNoneNearAsync(
            StubBackend.Over(NewMock(), (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([]))),
            new GeoPoint(10.77, 106.70), CancellationToken.None));
    }

    [Fact]
    public async Task Get_parking_lots_near_landmark_handles_empty_nearby_and_sorting()
    {
        var farLot = MakeLot(1, "Bãi Xa", lat: 21.0, lng: 105.8);
        var fewBackend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([farLot])),
            (nameof(IParkingBackendClient.SearchNearbyLotsAsync), args => (double)args![1]! < 100
                ? Task.FromResult<IReadOnlyList<NearbyLot>>([])
                : Task.FromResult<IReadOnlyList<NearbyLot>>([new NearbyLot(farLot, 1100)])));
        var tool = new GetParkingLotsTool(fewBackend, Opts(extended: true));

        var fewNear = (await tool.InvokeAsync(Args("""{"area_keyword":"Chợ Bến Thành"}"""), Context(), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal("Chợ Bến Thành", fewNear["landmark"]!.GetValue<string>());
        Assert.Contains(FewLots.OnlyLotsNote, fewNear["note"]!.GetValue<string>());

        var manyEmpty = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.SearchNearbyLotsAsync), _ => Task.FromResult<IReadOnlyList<NearbyLot>>([])));
        var manyNear = (await new GetParkingLotsTool(manyEmpty, Opts()).InvokeAsync(Args("""{"area_keyword":"Chợ Bến Thành"}"""), Context(), CancellationToken.None))
            .ToModelPayload()["data"]!;
        Assert.Contains("Không có bãi nào trong bán kính 5 km quanh Chợ Bến Thành", manyNear["note"]!.GetValue<string>());
    }

    // ── EstimateParkingFeeTool ──

    [Theory]
    [InlineData("""{"duration_minutes":60}""", "MISSING_LOT")]
    [InlineData("""{"lot_id":1}""", "MISSING_DURATION")]
    [InlineData("""{"lot_id":1,"duration_minutes":0}""", "MISSING_DURATION")]
    [InlineData("""{"lot_id":1,"duration_minutes":-30}""", "MISSING_DURATION")]
    public async Task Estimate_parking_fee_validates_required_arguments(string json, string expectedCode)
    {
        var tool = new EstimateParkingFeeTool(NewMock());

        var result = await tool.InvokeAsync(Args(json), Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(expectedCode, result.ErrorCode);
    }

    [Fact]
    public async Task Estimate_parking_fee_quotes_for_guest_and_authenticated_and_propagates_backend_errors()
    {
        var tool = new EstimateParkingFeeTool(NewMock());
        var now = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.FromHours(7));

        var guest = (await tool.InvokeAsync(Args("""{"lot_id":1,"duration_minutes":120}"""), Context(userId: null, now: now), CancellationToken.None))
            .ToModelPayload()["data"]!;
        Assert.Equal("khách vãng lai", guest["customer_type"]!.GetValue<string>());
        Assert.Equal("09:00 20/11/2026", guest["start_time"]!.GetValue<string>());
        Assert.Equal("35.000đ", guest["estimated_amount"]!.GetValue<string>());

        var authed = (await tool.InvokeAsync(
            Args("""{"lot_id":1,"duration_minutes":120,"start_time":"2026-11-20T14:00"}"""),
            Context(userId: "user001", now: now), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal("khách đăng ký", authed["customer_type"]!.GetValue<string>());
        Assert.Equal("14:00 20/11/2026", authed["start_time"]!.GetValue<string>());
        Assert.Equal("35.000đ", authed["estimated_amount"]!.GetValue<string>());

        var unknown = await tool.InvokeAsync(Args("""{"lot_id":999999,"duration_minutes":60}"""), Context(), CancellationToken.None);
        Assert.Equal("LOT_NOT_FOUND", unknown.ErrorCode);
    }

    // ── GetParkingPoliciesTool ──

    [Fact]
    public async Task Get_parking_policies_filters_backend_fallback_by_topic_and_formats_effective_date_in_vn_time()
    {
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetPoliciesAsync), _ => Task.FromResult<IReadOnlyList<PolicyInfo>>(
            [
                new("pricing", "Giá", "Nội dung giá"),
                new("security", "An ninh", "Nội dung an ninh")
            ])));
        var emptyCorpusTool = new GetParkingPoliciesTool(backend, new PolicyRetriever([]));

        var matched = (await emptyCorpusTool.InvokeAsync(Args("""{"topic":"pricing"}"""), Context(), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Single(matched["policies"]!.AsArray());
        Assert.Equal("pricing", matched["policies"]![0]!["topic"]!.GetValue<string>());

        var unmatched = (await emptyCorpusTool.InvokeAsync(Args("""{"topic":"unknown"}"""), Context(), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(2, unmatched["policies"]!.AsArray().Count);

        // 2026-11-19T20:00Z == 2026-11-20 03:00+07:00 → future chunk effective 2026-11-20 becomes active in VN time
        var chunks = new[]
        {
            new PolicyChunk("k", "pricing", "Giá", "V1", "cũ", 1, new DateOnly(2026, 11, 1), null),
            new PolicyChunk("k", "pricing", "Giá", "V2", "mới", 2, new DateOnly(2026, 11, 20), null)
        };
        var utcBoundaryNow = new DateTimeOffset(2026, 11, 19, 20, 0, 0, TimeSpan.Zero);
        var corpusRes = (await new GetParkingPoliciesTool(backend, new PolicyRetriever(chunks))
            .InvokeAsync(Args("""{"topic":"pricing"}"""), Context(now: utcBoundaryNow), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal("20/11/2026", corpusRes["effective_from"]!.GetValue<string>());
        Assert.Equal("mới", corpusRes["policies"]![0]!["content"]!.GetValue<string>());
    }
}
