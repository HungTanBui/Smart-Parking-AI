using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Prompts;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Infrastructure;
using SmartParking.Assistant.Infrastructure.Backend.Http;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Backend:Mode = Hybrid – real Backend (API Gateway) for "my vehicles", mock for what the Backend doesn't have yet.</summary>
public class HybridBackendTests
{
    private static readonly MockParkingBackendClient Mock =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private sealed class FakeToken(string? value) : IUserAccessToken
    {
        public string? Current => value;
    }

    private sealed class FakeBackend(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>One response per path (with its query first, then without); any other path → 404 (like a Gateway without that route).</summary>
    private sealed class RoutedBackend(Dictionary<string, (HttpStatusCode Status, string Body)> routes) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        /// <summary>Request bodies, read here because the client disposes a request once it is sent.</summary>
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            var uri = request.RequestUri!;
            var (status, body) = routes.TryGetValue(uri.PathAndQuery.TrimStart('/'), out var exact)
                ? exact
                : routes.TryGetValue(uri.AbsolutePath.TrimStart('/'), out var byPath) ? byPath
                : TariffQuote(uri, routes) ?? (HttpStatusCode.NotFound, "");
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>
    /// The Session/Booking quote APIs of a fake Backend that has a tariff: priced with the same tariff rules, so tests that are about
    /// tariff arithmetic keep it while Navi itself only shows the Backend's number (real data only, Khôi 28/11).
    /// </summary>
    private static (HttpStatusCode, string)? TariffQuote(Uri uri, Dictionary<string, (HttpStatusCode Status, string Body)> routes)
    {
        var path = uri.AbsolutePath.TrimStart('/');
        if (path is not ("api/v1/sessions/fee-estimate" or "api/v1/reservations/quote")
            || routes.Keys.FirstOrDefault(k => k.EndsWith("/pricing")) is not { } pricingKey) return null;
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var start = DateTimeOffset.Parse(q["entryTime"] ?? q["startTime"]!);
        var minutes = (int)(DateTimeOffset.Parse(q["exitTime"] ?? q["endTime"]!) - start).TotalMinutes;
        var pricing = System.Text.Json.JsonSerializer.Deserialize<BackendPricing>(
            System.Text.Json.JsonDocument.Parse(routes[pricingKey].Body).RootElement.GetProperty("data").GetRawText(),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var lot = BackendLotMapper.ToLotInfo(new BackendLot(Guid.Empty, "x", "x", "x", null, 0, 0, "Open", true, true, null, null, null, false, null, null, null),
            1, null, [], DateTimeOffset.Now);
        if (path.EndsWith("quote"))
        {
            var r = (long)LotTariff.ReservationFee(lot, pricing, start, minutes).Amount;
            return (HttpStatusCode.OK, "{\"success\":true,\"data\":{\"totalAmount\":" + r + ",\"baseAmount\":" + r + "}}");
        }
        var fee = (long)LotTariff.Calculate(lot, pricing, start, minutes).Amount;
        return (HttpStatusCode.OK, FeeEstimate(fee, fee, 0, 0, grace: fee == 0));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://gateway.test/") };
    }

    private const string TwoVehicles = """
        [
          {"vehicleId":"V1","licensePlate":"51K-123.45","engineType":"ev","vehicleBrand":"VinFast","vehicleModel":"VF8","vehicleColor":"Trắng","isActive":true},
          {"vehicleId":"V2","licensePlate":"30A-999.99","engineType":"gas/oil","vehicleBrand":null,"vehicleModel":null,"vehicleColor":null,"isActive":true},
          {"vehicleId":"V3","licensePlate":"59X-000.00","engineType":"gas/oil","isActive":false}
        ]
        """;

    private const string NewApiVehicles = """
        {"success":true,"message":"Lấy danh sách xe thành công.","data":[
          {"id":"2f0c…","vehicleCode":"veh-51k-12345","licensePlate":"51K-123.45","vehicleType":"Car","engineType":"ev",
           "vehicleBrand":"VinFast","vehicleModel":"VF8","customName":"Xe nhà","vehicleColor":"Trắng","accessRole":"Owner"},
          {"id":"9a1d…","vehicleCode":"veh-59x-00000","licensePlate":"59X-000.00","vehicleType":"Motorbike","engineType":"gas/oil","accessRole":"Owner"},
          {"id":"4c7e…","vehicleCode":"veh-30a-67890","licensePlate":"30A-678.90","vehicleType":"Car","engineType":"gas/oil","accessRole":"Owner"}
        ],"errors":null}
        """;

    [Fact]
    public async Task Signed_in_user_gets_their_vehicles_from_the_new_vehicle_api()
    {
        // Arrange
        var backend = new RoutedBackend(new() { ["api/vehicles"] = (HttpStatusCode.OK, NewApiVehicles) });
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var vehicles = await client.GetUserVehiclesAsync("b2c1e0f4-guid", CancellationToken.None);

        // Assert
        var request = Assert.Single(backend.Requests);
        Assert.Equal("http://gateway.test/api/vehicles", request.RequestUri!.ToString());
        Assert.Equal("jwt-abc", request.Headers.Authorization!.Parameter);
        Assert.Equal(["51K-123.45", "59X-000.00", "30A-678.90"], vehicles.Select(v => v.PlateNumber));
        Assert.Equal([VehicleCategories.Car, VehicleCategories.Motorbike, VehicleCategories.Car], vehicles.Select(v => v.VehicleType));
        Assert.True(vehicles[0].IsElectric);
    }

    [Fact]
    public async Task A_gateway_without_the_new_vehicle_api_falls_back_to_the_old_one()
    {
        // Arrange: develop today – only the old route exists
        var backend = new RoutedBackend(new() { ["api/user/vehicle/my-vehicles"] = (HttpStatusCode.OK, TwoVehicles) });
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var vehicles = await client.GetUserVehiclesAsync("b2c1e0f4-guid", CancellationToken.None);

        // Assert
        Assert.Equal(["http://gateway.test/api/vehicles", "http://gateway.test/api/user/vehicle/my-vehicles"],
            backend.Requests.Select(r => r.RequestUri!.ToString()));
        var request = backend.Requests[1];
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("jwt-abc", request.Headers.Authorization.Parameter);
        Assert.Equal(["51K-123.45", "30A-999.99"], vehicles.Select(v => v.PlateNumber));   // inactive one dropped
        Assert.True(vehicles[0].IsElectric);
        Assert.Equal("VinFast", vehicles[0].Brand);
        Assert.False(vehicles[1].IsElectric);
        Assert.Equal("", vehicles[1].Brand);
    }

    [Fact]
    public async Task A_user_without_a_token_gets_no_made_up_vehicles()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, "[]");
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken(null), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var vehicles = await client.GetUserVehiclesAsync("user001", CancellationToken.None);   // user001 has cars in the mock data

        // Assert
        Assert.Empty(backend.Requests);
        Assert.Empty(vehicles);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task A_backend_failure_is_reported_not_replaced_by_mock_data(HttpStatusCode status)
    {
        // Arrange
        var client = new HybridParkingBackendClient(new Factory(new FakeBackend(status, "{}")), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var call = () => client.GetUserVehiclesAsync("b2c1e0f4-guid", CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<HttpRequestException>(call);
    }

    [Fact]
    public async Task A_refused_user_token_is_a_session_expiry_not_a_backend_failure()
    {
        // Arrange: the Backend answers 401 to the forwarded JWT (expired, logged out, or logged in elsewhere)
        var client = new HybridParkingBackendClient(new Factory(new FakeBackend(HttpStatusCode.Unauthorized, "{}")), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var vehicles = () => client.GetUserVehiclesAsync("b2c1e0f4-guid", CancellationToken.None);
        var profile = () => AssistantOrchestrator.LoadProfileAsync(client, "b2c1e0f4-guid", NullLogger.Instance, CancellationToken.None);

        // Assert: not swallowed as "no profile", so the API can answer 401 and the frontend refreshes the token
        await Assert.ThrowsAsync<BackendSessionExpiredException>(vehicles);
        await Assert.ThrowsAsync<BackendSessionExpiredException>(profile);
    }

    private const string NguyenHueGuid = "356ddfb6-8a11-469b-af6a-9f092b92c9a0", OtherGuid = "11111111-2222-3333-4444-555555555555";

    private const string Lots = """
        {"success":true,"data":{"items":[
          {"id":"356ddfb6-8a11-469b-af6a-9f092b92c9a0","code":"bai-xe-nguyen-hue","name":"Bãi xe Nguyễn Huệ",
           "address":"68A Đường Nguyễn Huệ, Phường Bến Nghé, Quận 1, TP. Hồ Chí Minh","description":"Bãi đỗ ô tô nhiều tầng.",
           "latitude":10.774364,"longitude":106.70395,"status":"Open","isActive":true,"is24Hours":true,"openTime":null,"closeTime":null,
           "contactPhone":null,"isCovered":true,"amenities":["AccessibleSlots","Camera"],"supportedVehicleTypes":["Car"],
           "slots":{"total":401,"available":74,"reserved":100,"occupied":203,"maintenance":24,"occupancyRate":75.6}},
          {"id":"11111111-2222-3333-4444-555555555555","code":"bai-xe-thao-dien","name":"Bãi xe Thảo Điền",
           "address":"12 Quốc Hương, Phường Thảo Điền, TP. Thủ Đức, TP. Hồ Chí Minh","description":"Bãi ngoài trời.",
           "latitude":10.8040,"longitude":106.7380,"status":"Open","isActive":true,"is24Hours":false,"openTime":"06:00","closeTime":"22:00",
           "contactPhone":"0281234567","isCovered":false,"amenities":["EvCharging"],"supportedVehicleTypes":["Car","Motorbike"],
           "slots":{"total":50,"available":0,"reserved":0,"occupied":50,"maintenance":0,"occupancyRate":100}}
        ],"page":1,"pageSize":50,"totalCount":2,"totalPages":1}}
        """;

    private const string DefaultPricing = """
        {"success":true,"data":{"graceMinutes":15,"roundingMinutes":15,"firstBlockMinutes":90,"firstBlockPrice":30000,"hourlyPrice":10000,
         "extendedBlockMinutes":720,"extendedBlockPrice":75000,"overnightFee":50000,"overnightStart":"22:00","overnightEnd":"06:00",
         "monthlyFee":1600000,"maxDynamicMultiplier":1.5}}
        """;

    /// <summary>The Parking service of Sprint 3: two lots, a tariff for Nguyễn Huệ only (the other one answers 404), facility-info per lot.</summary>
    private static RoutedBackend ParkingService(HttpStatusCode facilityStatus = HttpStatusCode.OK) => new(new()
    {
        ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
        [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
        [$"api/v1/slots/facility-info?lotId={NguyenHueGuid}"] = (facilityStatus, FacilityInfo),
        [$"api/v1/slots/facility-info?lotId={OtherGuid}"] = (facilityStatus, ThaoDienFacilityInfo)
    });

    private static HybridParkingBackendClient LotClient(RoutedBackend backend) =>
        new(new Factory(backend), new FakeToken(null), NullLogger<HybridParkingBackendClient>.Instance);

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Per_lot_details_are_kept_a_minute_while_the_lot_list_refreshes()
    {
        // Arrange: live 11/11/2026 the 15 s refresh of every lot's details went past the Gateway's 100 requests / minute
        var backend = new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
            [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
            [$"api/v1/parking-lots/{NguyenHueGuid}/dynamic-pricing"] = (HttpStatusCode.OK, """{"data":null}"""),
            [$"api/v1/slots/facility-info?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, FacilityInfo),
            [$"api/v1/slots/facility-info?lotId={OtherGuid}"] = (HttpStatusCode.OK, ThaoDienFacilityInfo),
            [$"api/v1/slots?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, """{"data":[]}"""),
            [$"api/v1/slots?lotId={OtherGuid}"] = (HttpStatusCode.OK, """{"data":[]}""")
        });
        var clock = new FakeClock();
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken(null), NullLogger<HybridParkingBackendClient>.Instance, clock);
        await client.GetParkingLotsAsync(CancellationToken.None);
        var first = backend.Requests.Count;

        // Act
        clock.Now += TimeSpan.FromSeconds(20);
        await client.GetParkingLotsAsync(CancellationToken.None);
        var afterListRefresh = backend.Requests.Count - first;
        clock.Now += TimeSpan.FromSeconds(45);
        await client.GetParkingLotsAsync(CancellationToken.None);
        var afterDetailsExpire = backend.Requests.Count - first - afterListRefresh;

        // Assert
        Assert.Equal(8, first);
        Assert.Equal(1, afterListRefresh);      // the lot list only
        Assert.Equal(6, afterDetailsExpire);    // lots, dynamic pricing, 2 facility-info, 2 slot lists; tariffs stay 5 minutes
    }

    [Fact]
    public async Task A_failed_lot_detail_is_retried_at_the_next_refresh()
    {
        // Arrange
        var backend = ParkingService(HttpStatusCode.TooManyRequests);
        var clock = new FakeClock();
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken(null), NullLogger<HybridParkingBackendClient>.Instance, clock);
        await client.GetParkingLotsAsync(CancellationToken.None);

        // Act
        clock.Now += TimeSpan.FromSeconds(20);
        await client.GetParkingLotsAsync(CancellationToken.None);

        // Assert
        Assert.Equal(4, backend.Requests.Count(r => r.RequestUri!.PathAndQuery.Contains("facility-info")));
    }

    [Fact]
    public async Task Lots_come_from_the_lot_api_with_their_tariff_and_floors()
    {
        // Arrange
        var backend = ParkingService();
        var client = LotClient(backend);

        // Act
        var lots = await client.GetParkingLotsAsync(CancellationToken.None);
        await client.GetParkingLotAsync(NguyenHueLot.Id, CancellationToken.None);   // within 15 s: served from cache

        // Assert
        Assert.Equal(8, backend.Requests.Count);   // lots, 2 tariffs, 1 dynamic pricing (only the lot that may raise), 2 facility-info, 2 slot lists – once
        var nguyenHue = Assert.Single(lots, l => l.Id == NguyenHueLot.Id);
        Assert.Equal((74, 401), (nguyenHue.AvailableSpots, nguyenHue.TotalCapacity));
        Assert.Equal(new FloorAvailability("Tầng G (Tầng trệt)", 12, 101), nguyenHue.Floors[0]);
        Assert.Contains("30.000đ cho 90 phút đầu", nguyenHue.PriceNote);
        Assert.Equal("Bãi đỗ ô tô nhiều tầng", nguyenHue.Rules);   // the lot's own description, no built-in rules (real data only)
        Assert.Null(nguyenHue.Phone);                                // the lot published no phone: none is made up
        Assert.Equal("TP. Hồ Chí Minh – Quận 1", nguyenHue.Area);
        Assert.True(nguyenHue.IsOpenNow);

        var thaoDien = Assert.Single(lots, l => l.Code == "bai-xe-thao-dien");
        Assert.Equal(NguyenHueLot.Id + 1, thaoDien.Id);
        Assert.Equal("06:00–22:00", thaoDien.OperatingHours);
        Assert.True(thaoDien.IsFull);
        Assert.False(nguyenHue.SpotsUnknown);
        Assert.True(thaoDien.HasEvCharging);
        Assert.Contains(VehicleCategories.Motorbike, thaoDien.VehicleTypes);
        Assert.Equal("chưa có bảng giá", thaoDien.PriceNote);
        Assert.Equal("chưa có bảng giá", thaoDien.OvernightNote);   // not "free overnight"
        Assert.Equal(new FloorAvailability("Tầng 1", 0, 50), Assert.Single(thaoDien.Floors));   // any lot with slots, not only the seed lot
    }

    [Fact]
    public async Task A_nearby_search_measures_from_the_lot_coordinates()
    {
        // Arrange
        var client = LotClient(ParkingService());
        var benThanh = new GeoPoint(10.7725, 106.6980);

        // Act
        var near = await client.SearchNearbyLotsAsync(benThanh, 2, CancellationToken.None);
        var wide = await client.SearchNearbyLotsAsync(benThanh, 20, CancellationToken.None);

        // Assert
        Assert.Equal(NguyenHueLot.Id, Assert.Single(near).Lot.Id);
        Assert.InRange(near[0].DistanceKm, 0.4, 0.8);
        Assert.Equal(["bai-xe-nguyen-hue", "bai-xe-thao-dien"], wide.Select(n => n.Lot.Code));   // nearest first
    }

    [Theory]
    // Expected amounts are what the Session service charges at exit (SessionFeeCalculator, Sprint 4)
    [InlineData("2026-10-21T08:00:00+07:00", 10, 0)]          // grace period
    [InlineData("2026-10-21T08:00:00+07:00", 15, 0)]          // exactly the grace period is still free
    [InlineData("2026-10-21T08:00:00+07:00", 16, 30_000)]     // first block
    [InlineData("2026-10-21T08:00:00+07:00", 90, 30_000)]
    [InlineData("2026-10-21T08:00:00+07:00", 91, 40_000)]     // 105 min after rounding → one started hour
    [InlineData("2026-10-21T08:00:00+07:00", 120, 40_000)]
    [InlineData("2026-10-21T08:00:00+07:00", 180, 50_000)]    // 90 min after the first block = 2 started hours
    [InlineData("2026-10-21T21:00:00+07:00", 120, 90_000)]    // touches 22:00–06:00 → +50.000đ
    [InlineData("2026-10-21T20:00:00+07:00", 120, 40_000)]    // leaves at 22:00 sharp: no overnight
    [InlineData("2026-10-21T05:30:00+07:00", 60, 80_000)]     // still inside the previous night's window
    [InlineData("2026-10-21T18:00:00+07:00", 13 * 60, 200_000)]   // 150.000đ + one night
    [InlineData("2026-10-21T08:00:00+07:00", 24 * 60, 310_000)]   // 30.000đ + 23 started hours + one night
    [InlineData("2026-10-21T08:00:00+07:00", 30 * 60, 385_000)]   // 260.000đ for 24 h + one 12-h block + one night
    [InlineData("2026-10-21T20:00:00+07:00", 36 * 60, 435_000)]   // 260.000đ + one 12-h block + two nights
    public async Task The_fee_follows_the_lot_tariff_from_the_backend(string start, int minutes, int expected)
    {
        // Arrange
        var client = LotClient(ParkingService());

        // Act
        var quote = await client.EstimateFeeAsync(NguyenHueLot.Id, DateTimeOffset.Parse(start), minutes, isGuest: true, CancellationToken.None);

        // Assert
        Assert.True(quote.Success);
        Assert.Equal(expected, quote.Value!.Amount);
    }

    [Fact]
    public async Task A_fee_needs_a_known_lot_with_a_tariff()
    {
        // Arrange
        var client = LotClient(ParkingService());

        // Act
        var unknown = await client.EstimateFeeAsync(999, DateTimeOffset.Now.AddHours(1), 60, false, CancellationToken.None);
        var noTariff = await client.EstimateFeeAsync(NguyenHueLot.Id + 1, DateTimeOffset.Now.AddHours(1), 60, false, CancellationToken.None);

        // Assert
        Assert.Equal("LOT_NOT_FOUND", unknown.ErrorCode);
        Assert.Equal("NO_TARIFF", noTariff.ErrorCode);
    }

    [Fact]
    public async Task With_few_lots_a_search_with_no_result_names_them()
    {
        // Arrange
        var client = LotClient(ParkingService());
        var fptHcm = new GeoPoint(10.8411, 106.8099);

        // Act
        var hint = FewLots.Hint(await client.GetParkingLotsAsync(CancellationToken.None));
        var mockHint = FewLots.Hint(await Mock.GetParkingLotsAsync(CancellationToken.None));
        var farAway = await FewLots.AllWhenNoneNearAsync(client, fptHcm, CancellationToken.None);
        var mockFarAway = await FewLots.AllWhenNoneNearAsync(Mock, fptHcm, CancellationToken.None);

        // Assert
        Assert.Equal("Hiện hệ thống mới có Bãi xe Nguyễn Huệ (TP. Hồ Chí Minh – Quận 1), " +
                     "Bãi xe Thảo Điền (TP. Hồ Chí Minh – TP. Thủ Đức).", hint);
        Assert.Equal(["bai-xe-thao-dien", "bai-xe-nguyen-hue"], farAway!.Select(n => n.Lot.Code));   // nearest first
        Assert.Null(mockHint);   // hundreds of lots: keep suggesting areas / a wider radius
        Assert.Null(mockFarAway);
    }

    [Fact]
    public async Task A_one_letter_keyword_finds_only_the_lot_named_by_that_letter()
    {
        // Arrange: the Backend Lot2 seed names its lots "Bãi xe nhiều tầng A" / "… B"
        var client = LotClient(new RoutedBackend(new() { ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots.Replace("Bãi xe Nguyễn Huệ", "Bãi xe nhiều tầng A")) }));
        var tool = new GetParkingLotsTool(client, Options.Create(new SmartParking.Assistant.Application.Configuration.AssistantOptions()));
        var context = new ToolContext { ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5) };

        // Act
        var result = await tool.InvokeAsync(new ToolArguments(new JsonObject { ["area_keyword"] = "A" }), context, CancellationToken.None);

        // Assert: "a" is in nearly every name and address; before 22/10 all lots came back
        var lots = result.ToModelPayload()["data"]!["lots"]!.AsArray();
        Assert.Equal("Bãi xe nhiều tầng A", (string?)Assert.Single(lots)!["name"]);
    }

    [Fact]
    public async Task What_the_backend_does_not_have_yet_is_reported_as_not_ready()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, "{}");
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);
        Func<Task>[] calls =
        [
            () => client.GetPoliciesAsync(CancellationToken.None),
            () => client.GetAccountAsync("u1", CancellationToken.None),
        ];

        // Act + Assert
        foreach (var call in calls) await Assert.ThrowsAsync<BackendFeatureUnavailableException>(call);
        Assert.Empty(backend.Requests);
    }

    private sealed class PoliciesTool(IParkingBackendClient backend) : AssistantTool
    {
        public override string Name => "get_parking_policies";
        public override string Description => "";

        public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct) =>
            ToolResult.Ok(await backend.GetPoliciesAsync(ct));
    }

    [Fact]
    public async Task A_feature_without_a_backend_api_tells_the_user_it_is_not_ready()
    {
        // Arrange
        var client = new HybridParkingBackendClient(new Factory(new FakeBackend(HttpStatusCode.OK, "{}")), new FakeToken(null),
            NullLogger<HybridParkingBackendClient>.Instance);
        var registry = new ToolRegistry([new PoliciesTool(client)], NullLogger<ToolRegistry>.Instance);
        var context = new ToolContext { ConversationId = "c1", UserId = null, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5) };

        // Act
        var result = await registry.InvokeAsync(new LlmToolCall("call-1", "get_parking_policies", new JsonObject()), context, CancellationToken.None);

        // Assert
        Assert.Equal("NOT_AVAILABLE", result.ErrorCode);
        Assert.Contains("quy định chung của hệ thống", result.ErrorMessage);
        Assert.DoesNotContain("thử lại", result.ErrorMessage);   // not a failure: retrying won't help
    }

    private const string Profile = """
        {"success":true,"message":"User profile retrieved successfully.",
         "data":{"email":"d***@gmail.com","fullName":"Đào Minh Khôi","phoneNumber":null,"roleName":"User","avatarUrl":null},"errors":null}
        """;

    [Fact]
    public async Task Signed_in_user_gets_their_profile_from_identity_with_their_token()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, Profile);
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var profile = await client.GetProfileAsync("b2c1e0f4-guid", CancellationToken.None);

        // Assert
        var request = Assert.Single(backend.Requests);
        Assert.Equal("http://gateway.test/api/user/profile", request.RequestUri!.ToString());
        Assert.Equal("jwt-abc", request.Headers.Authorization!.Parameter);
        Assert.Equal(new UserProfile("Đào Minh Khôi", null, "d***@gmail.com"), profile);
    }

    [Fact]
    public async Task Demo_user_without_a_token_has_no_profile()
    {
        // Arrange
        var backend = new FakeBackend(HttpStatusCode.OK, Profile);
        var client = new HybridParkingBackendClient(new Factory(backend), new FakeToken(null), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var profile = await client.GetProfileAsync("user001", CancellationToken.None);

        // Assert
        Assert.Null(profile);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task An_identity_failure_leaves_the_turn_without_a_profile_instead_of_failing_it()
    {
        // Arrange
        var client = new HybridParkingBackendClient(new Factory(new FakeBackend(HttpStatusCode.ServiceUnavailable, "{}")), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance);

        // Act
        var profile = await AssistantOrchestrator.LoadProfileAsync(client, "b2c1e0f4-guid", NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.Null(profile);
    }

    [Fact]
    public void The_profile_never_goes_into_the_prompt()
    {
        // Arrange
        var context = new ToolContext
        {
            ConversationId = "c1", UserId = "u1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5),
            Profile = new UserProfile("Đào Minh Khôi", "0901234567", "d***@gmail.com")
        };

        // Act
        var prompt = SystemPromptBuilder.BuildContext(context) + SystemPromptBuilder.BuildStatic(context);

        // Assert
        Assert.DoesNotContain("Minh Khôi", prompt);
        Assert.DoesNotContain("0901234567", prompt);
        Assert.DoesNotContain("d***@gmail.com", prompt);
    }

    private const string FacilityInfo = """
        {"success":true,"message":"Success","data":{"code":"bai-xe-nguyen-hue","totalCapacity":401,"availableSlots":42,
         "floors":[{"floorNumber":0,"name":"Tầng G (Tầng trệt)","totalSlots":101,"availableSlots":12},
                   {"floorNumber":3,"name":"Tầng 3 (Sân thượng)","totalSlots":104,"availableSlots":30}]},"errors":null}
        """;

    private const string ThaoDienFacilityInfo = """
        {"success":true,"message":"Success","data":{"code":"bai-xe-thao-dien","totalCapacity":50,"availableSlots":0,
         "floors":[{"floorNumber":1,"name":"Tầng 1","totalSlots":50,"availableSlots":0}]},"errors":null}
        """;

    [Fact]
    public async Task A_facility_info_failure_leaves_out_the_floors_but_keeps_the_lots()
    {
        // Arrange
        var client = LotClient(ParkingService(HttpStatusCode.BadGateway));

        // Act
        var lots = await client.GetParkingLotsAsync(CancellationToken.None);

        // Assert
        var nguyenHue = Assert.Single(lots, l => l.Id == NguyenHueLot.Id);
        Assert.Empty(nguyenHue.Floors);
        Assert.Equal(74, nguyenHue.AvailableSpots);   // the count comes from the lot API
    }

    [Fact]
    public async Task A_lot_without_slots_yet_has_an_unknown_count_not_zero_free()
    {
        // Arrange
        var client = LotClient(new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots.Replace("\"slots\":{\"total\":50,\"available\":0", "\"slots\":{\"total\":0,\"available\":0"))
        }));

        // Act
        var lot = (await client.GetParkingLotsAsync(CancellationToken.None)).Single(l => l.Code == "bai-xe-thao-dien");

        // Assert
        Assert.True(lot.SpotsUnknown);
        Assert.False(lot.IsFull);
    }

    [Fact]
    public async Task A_lot_api_failure_is_reported_not_replaced_by_mock_data()
    {
        // Arrange
        var client = LotClient(new RoutedBackend(new() { ["api/v1/parking-lots"] = (HttpStatusCode.BadGateway, "") }));

        // Act
        var call = () => client.GetParkingLotsAsync(CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<HttpRequestException>(call);
    }

    private const string Floors = """
        {"success":true,"data":[{"id":"aaaaaaaa-0000-0000-0000-000000000000","floorNumber":0,"name":"Tầng G (Tầng trệt)"},
                                {"id":"bbbbbbbb-0000-0000-0000-000000000000","floorNumber":1,"name":"Tầng 1 (Tầng F1)"}]}
        """;

    // Status / slotType are the Backend enums as numbers: Available = 0, Occupied = 2; Standard = 0, VIP = 1, EV = 3.
    private const string Slots = """
        {"success":true,"data":[
          {"slotCode":"1-A01","floorId":"bbbbbbbb-0000-0000-0000-000000000000","zoneName":"Khu A","slotNumber":1,"status":0,"slotType":0,"isNearElevator":true},
          {"slotCode":"G-D10","floorId":"aaaaaaaa-0000-0000-0000-000000000000","zoneName":"Khu D","slotNumber":10,"status":0,"slotType":0,"isNearElevator":true},
          {"slotCode":"G-D09","floorId":"aaaaaaaa-0000-0000-0000-000000000000","zoneName":"Khu D","slotNumber":9,"status":2,"slotType":0,"isNearElevator":true},
          {"slotCode":"G-A01","floorId":"aaaaaaaa-0000-0000-0000-000000000000","zoneName":"Khu A","slotNumber":1,"status":0,"slotType":1,"isNearElevator":true}
        ]}
        """;

    private static RoutedBackend ParkingServiceWithSlots() => new(new()
    {
        ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
        [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
        [$"api/v1/parking-lots/{NguyenHueGuid}/floors"] = (HttpStatusCode.OK, Floors),
        [$"api/v1/slots?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, Slots)
    });

    [Fact]
    public async Task Slots_come_from_the_slot_api_with_their_floor()
    {
        // Arrange
        var client = LotClient(ParkingServiceWithSlots());

        // Act
        var slots = await client.GetLotSlotsAsync(NguyenHueLot.Id, CancellationToken.None);
        var unknownLot = await client.GetLotSlotsAsync(42, CancellationToken.None);

        // Assert
        Assert.Equal(4, slots.Count);
        Assert.Equal(new LotSlot("G-D10", 0, "Tầng G (Tầng trệt)", "Khu D", 10, LotSlotType.Standard, true, true), slots[1]);
        Assert.False(slots[2].IsFree);
        Assert.Equal(LotSlotType.Vip, slots[3].Type);
        Assert.Empty(unknownLot);
    }

    [Fact]
    public async Task Slots_read_the_string_enums_the_Backend_sends_since_sprint_3()
    {
        // Arrange: same slots as Slots, with status / slotType as strings
        var strings = Slots
            .Replace("\"status\":0", "\"status\":\"Available\"").Replace("\"status\":2", "\"status\":\"Occupied\"")
            .Replace("\"slotType\":0", "\"slotType\":\"Standard\"").Replace("\"slotType\":1", "\"slotType\":\"VIP\"");
        var client = LotClient(new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
            [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
            [$"api/v1/parking-lots/{NguyenHueGuid}/floors"] = (HttpStatusCode.OK, Floors),
            [$"api/v1/slots?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, strings)
        }));

        // Act
        var slots = await client.GetLotSlotsAsync(NguyenHueLot.Id, CancellationToken.None);

        // Assert
        Assert.Equal(4, slots.Count);
        Assert.True(slots[1].IsFree);
        Assert.False(slots[2].IsFree);
        Assert.Equal(LotSlotType.Vip, slots[3].Type);
    }

    [Theory]
    [InlineData("Gợi ý chỗ đỗ tối ưu cho mình ở Bãi xe Nguyễn Huệ")]
    [InlineData("bãi Nguyễn Huệ nên đỗ chỗ nào?")]
    [InlineData("chỗ nào tốt nhất ở bãi xe Nguyễn Huệ")]
    public async Task A_spot_question_naming_a_lot_is_answered_with_a_real_free_slot(string message)
    {
        // Arrange
        var client = LotClient(ParkingServiceWithSlots());
        var guest = new ToolContext { ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5) };

        // Act
        var answer = await SpotSuggestion.AnswerAsync(message, null, guest, client, NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.NotNull(answer);
        Assert.Equal(("select_slot", "G-D10", NguyenHueLot.Id), (answer.Action?.Type, answer.Action?.SlotCode, answer.Action?.LotId));
    }

    [Fact]
    public async Task A_lot_with_charging_slots_has_ev_charging_even_without_the_amenity()
    {
        // Arrange: Lot2 seed – lot B has charging slots but no "EvCharging" amenity
        var withCharger = Slots.Replace("\"slotCode\":\"G-A01\",\"floorId\":\"aaaaaaaa-0000-0000-0000-000000000000\",\"zoneName\":\"Khu A\",\"slotNumber\":1,\"status\":0,\"slotType\":1",
            "\"slotCode\":\"EV04\",\"floorId\":\"aaaaaaaa-0000-0000-0000-000000000000\",\"zoneName\":\"Khu EV\",\"slotNumber\":4,\"status\":0,\"slotType\":3");
        var client = LotClient(new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
            [$"api/v1/slots?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, withCharger)
        }));

        // Act
        var nguyenHue = (await client.GetParkingLotsAsync(CancellationToken.None)).Single(l => l.Id == NguyenHueLot.Id);

        // Assert
        Assert.True(nguyenHue.HasEvCharging);
        Assert.Equal(1, nguyenHue.FreeChargingSlots);
    }

    [Fact]
    public async Task A_follow_up_without_a_lot_name_uses_the_lot_of_the_previous_reply()
    {
        // Arrange
        var client = LotClient(ParkingServiceWithSlots());
        var guest = new ToolContext { ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5) };
        const string previous = "Mình gợi ý ô **G-D10** ở Khu D, Tầng G – Bãi xe Nguyễn Huệ: đang trống.";

        // Act
        var answer = await SpotSuggestion.AnswerAsync("có trụ sạc ev không?", previous, guest, client, NullLogger.Instance, CancellationToken.None);
        var noContext = await SpotSuggestion.AnswerAsync("có trụ sạc ev không?", null, guest, client, NullLogger.Instance, CancellationToken.None);

        // Assert: that lot has no charging slot in this fixture
        Assert.NotNull(answer);
        Assert.StartsWith("Bãi xe Nguyễn Huệ không có ô sạc xe điện.", answer.Reply);
        Assert.Null(noContext);
    }

    private static readonly DateTimeOffset Morning = new(2026, 10, 22, 9, 0, 0, TimeSpan.FromHours(7));

    [Theory]
    [InlineData("Bảng giá bãi Nguyễn Huệ thế nào?", null, "Bảng giá Bãi xe Nguyễn Huệ: gửi không quá 15 phút miễn phí; 30.000đ cho 90 phút đầu, sau đó 10.000đ mỗi giờ (chưa đủ giờ tính tròn 1 giờ)")]
    [InlineData("giá bãi Nguyễn Huệ", null, "Bảng giá Bãi xe Nguyễn Huệ:")]
    [InlineData("Gửi 3 tiếng ở bãi Nguyễn Huệ bao nhiêu tiền?", null, "Gửi xe 3 tiếng ở Bãi xe Nguyễn Huệ khoảng **50.000đ**")]
    [InlineData("gui 13 tieng o bai Nguyen Hue", null, "Gửi xe 13 tiếng ở Bãi xe Nguyễn Huệ khoảng **150.000đ**")]
    [InlineData("gửi 13 tiếng ở bãi Nguyễn Huệ đắt không", null, "Gửi xe 13 tiếng ở Bãi xe Nguyễn Huệ khoảng **150.000đ**")]
    [InlineData("gửi 1 tiếng rưỡi thì hết bao nhiêu?", "Mình đã chọn cho bạn ô **G-D10** ở Khu D, Tầng G – Bãi xe Nguyễn Huệ.",
        "Gửi xe 1 tiếng 30 phút ở Bãi xe Nguyễn Huệ khoảng **30.000đ**")]
    [InlineData("toi gui tu 6 gio chieu toi 7 gio sang hom sau thi het bao nhieu", "Bảng giá Bãi xe Nguyễn Huệ: ...",
        "Gửi xe 13 tiếng từ 18:00 ở Bãi xe Nguyễn Huệ khoảng **200.000đ**")]   // 18:00–07:00 touches one night
    [InlineData("Gửi xe 2 tiếng từ 21h ở bãi Nguyễn Huệ hết bao nhiêu tiền?", null,
        "Gửi xe 2 tiếng từ 21:00 ở Bãi xe Nguyễn Huệ khoảng **90.000đ**")]   // asked at 09:00: priced from 21:00, not from now
    [InlineData("lúc 7 giờ sáng gửi 2 tiếng ở bãi Nguyễn Huệ bao nhiêu tiền", null,
        "Gửi xe 2 tiếng từ 07:00 23/10 ở Bãi xe Nguyễn Huệ khoảng **40.000đ**")]   // 07:00 has passed at 09:00 → tomorrow
    [InlineData("tối nay lúc 10 giờ tối gửi 3 tiếng ở bãi Nguyễn Huệ bao nhiêu tiền", null,
        "Gửi xe 3 tiếng từ 22:00 ở Bãi xe Nguyễn Huệ khoảng **100.000đ**")]
    [InlineData("Bãi Thảo Điền giá bao nhiêu?", null, "Bãi xe Thảo Điền chưa có bảng giá trên hệ thống")]
    public async Task A_price_question_is_answered_from_the_backend_tariff(string message, string? previousReply, string expectedStart)
    {
        // Arrange
        var client = LotClient(ParkingService());

        // Act
        var answer = await PriceQuestion.AnswerAsync(message, previousReply, client, Morning, CancellationToken.None);

        // Assert
        Assert.NotNull(answer);
        Assert.StartsWith(expectedStart, answer.Reply);
    }

    [Fact]
    public async Task The_tariff_states_the_dynamic_pricing_cap()
    {
        // Act
        var answer = await PriceQuestion.AnswerAsync("bảng giá bãi Nguyễn Huệ", null, LotClient(ParkingService()), Morning, CancellationToken.None);

        // Assert
        Assert.Contains("giờ đông khách giá có thể tăng tối đa 1,5 lần", answer!.Reply);
    }

    [Fact]
    public async Task Lots_are_compared_on_the_same_stay_and_a_lot_without_tariff_is_named()
    {
        // Act
        var answer = await PriceQuestion.AnswerAsync("so sánh giá các bãi", null, LotClient(ParkingService()), Morning, CancellationToken.None);

        // Assert: 2 hours = 30.000đ for 90 minutes + the 30 minutes left charged as a whole hour, as the Session service does
        Assert.Equal(string.Join("\n",
            "Gửi 2 tiếng ở các bãi:", "- **Bãi xe Nguyễn Huệ**: 40.000đ", " Bãi xe Thảo Điền chưa có bảng giá.",
            "Đây là ước tính theo bảng giá, tính từ bây giờ (09:00), đã gồm phí qua đêm nếu lượt gửi chạm khung đêm."), answer!.Reply);
    }

    [Fact]
    public async Task A_comparison_from_a_stated_start_includes_the_night()
    {
        // Act
        var answer = await PriceQuestion.AnswerAsync("so sánh giá gửi 2 tiếng từ 21h", null, LotClient(ParkingService()), Morning, CancellationToken.None);

        // Assert
        Assert.Contains("- **Bãi xe Nguyễn Huệ**: 90.000đ", answer!.Reply);
        Assert.EndsWith("tính từ 21:00, đã gồm phí qua đêm nếu lượt gửi chạm khung đêm.", answer.Reply);
    }

    [Fact]
    public async Task A_named_lot_is_priced_even_when_there_are_too_many_lots_to_list()
    {
        // Arrange: 7 lots (the shared database had 15 after QA runs); listing every lot is capped at 5, one named lot is not
        var extra = string.Join("", Enumerable.Range(1, 5).Select(i => $$"""
            ,{"id":"99999999-0000-0000-0000-00000000000{{i}}","code":"qa-{{i}}","name":"Bãi QA {{i}}","address":"x","latitude":10.7,"longitude":106.7,
             "status":"Open","isActive":true,"is24Hours":true,"supportedVehicleTypes":["Car"],"slots":{"total":10,"available":5} }
            """));
        var client = LotClient(new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots.Replace("],\"page\"", extra + "],\"page\"")),
            [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing)
        }));

        // Act
        var named = await PriceQuestion.AnswerAsync("gửi 2 tiếng ở bãi Nguyễn Huệ bao nhiêu tiền", null, client, Morning, CancellationToken.None);
        var listing = await PriceQuestion.AnswerAsync("bảng giá", null, client, Morning, CancellationToken.None);

        // Assert
        Assert.Equal(7, (await client.GetParkingLotsAsync(CancellationToken.None)).Count);
        Assert.StartsWith("Gửi xe 2 tiếng ở Bãi xe Nguyễn Huệ khoảng **40.000đ**", named!.Reply);
        Assert.StartsWith("Bảng giá các bãi:", listing!.Reply);   // capped list, not a hand-off to the model (live test 02/12)
        Assert.EndsWith("bãi đang mở còn nhiều chỗ nhất; bạn nhắn tên bãi khác để xem giá bãi đó nhé.", listing.Reply);   // only priced lots count
        Assert.DoesNotContain("Bãi QA", listing.Reply);
    }

    [Fact]
    public async Task A_tariff_question_without_a_lot_lists_every_lot_instead_of_waiting_for_the_model()
    {
        // Act
        var answer = await PriceQuestion.AnswerAsync("bảng giá", null, LotClient(ParkingService()), Morning, CancellationToken.None);

        // Assert
        Assert.StartsWith("Bảng giá các bãi:\n- **Bãi xe Nguyễn Huệ**: gửi không quá 15 phút miễn phí", answer!.Reply);
        Assert.Contains("+50.000đ mỗi đêm gửi qua khung 22:00–06:00", answer.Reply);
        Assert.Contains("Bãi xe Thảo Điền chưa có bảng giá.", answer.Reply);
    }

    [Fact]
    public async Task A_stay_without_a_lot_is_priced_at_every_lot() =>
        Assert.StartsWith("Gửi 3 tiếng ở các bãi:\n- **Bãi xe Nguyễn Huệ**: 50.000đ",
            (await PriceQuestion.AnswerAsync("gửi 3 tiếng bao nhiêu tiền?", null, LotClient(ParkingService()), Morning, CancellationToken.None))!.Reply);

    [Theory]
    [InlineData("số dư tài khoản của tôi bao nhiêu tiền?")]
    [InlineData("xe của tôi đã gửi bao nhiêu tiền rồi")]
    [InlineData("đặt chỗ gửi 2 tiếng ở bãi Nguyễn Huệ")]   // a booking, not a price question
    public async Task Price_questions_about_the_users_own_stay_or_a_booking_are_left_to_the_model(string message) =>
        Assert.Null(await PriceQuestion.AnswerAsync(message, null, LotClient(ParkingService()), Morning, CancellationToken.None));

    [Theory]
    [InlineData(null, typeof(HybridParkingBackendClient))]   // default
    [InlineData("Hybrid", typeof(HybridParkingBackendClient))]
    [InlineData("mock", typeof(MockParkingBackendClient))]
    public void Backend_mode_picks_the_implementation(string? mode, Type expected)
    {
        // Arrange
        var settings = new Dictionary<string, string?> { ["MockData:Seed"] = "42" };
        if (mode is not null) (settings["Backend:Mode"], settings["Backend:AllowMockForTests"]) = (mode, "true");
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IUserAccessToken>(new FakeToken(null))
            .AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        // Act
        var backend = services.BuildServiceProvider().GetRequiredService<IParkingBackendClient>();

        // Assert
        Assert.IsType(expected, backend);
    }

    // ── Reservations (Module 4 task 23): the Parking service's reservation API ──
    private const string ReservationGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private static string ReservationJson(string status) => $$"""
        {"success":true,"message":"ok","data":{"id":"{{ReservationGuid}}","reservationCode":"RES-20261104-000001",
         "parkingLotId":"{{NguyenHueGuid}}","slotId":"99999999-0000-0000-0000-000000000001","slotCode":"G-A01",
         "plateNumber":"51K-123.45","vehicleType":"car4","startTime":"2026-11-05T11:00:00","endTime":"2026-11-05T13:00:00",
         "holdExpiresAt":"2026-11-04T10:15:00","remainingHoldSeconds":900,"status":"{{status}}","totalAmount":40000} }
        """;

    // Booking returns a bare array since BE df43cca (16/11).
    private const string OneFreeSlot = """[{"slotCode":"G-A01"}]""";

    private static RoutedBackend ReservationService(string availability = OneFreeSlot,
        (HttpStatusCode Status, string Body)? pending = null) => new(new()
    {
        ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
        [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
        [$"api/v1/slots/facility-info?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, FacilityInfo),
        [$"api/v1/slots/facility-info?lotId={OtherGuid}"] = (HttpStatusCode.OK, ThaoDienFacilityInfo),
        ["api/vehicles"] = (HttpStatusCode.OK, NewApiVehicles),
        ["api/v1/reservations/availability"] = (HttpStatusCode.OK, availability),
        ["api/v1/reservations/pending"] = pending ?? (HttpStatusCode.Created, ReservationJson("Pending")),
        [$"api/v1/reservations/{ReservationGuid}"] = (HttpStatusCode.OK, ReservationJson("Pending")),
        [$"api/v1/reservations/{ReservationGuid}/cancel"] = (HttpStatusCode.OK, ReservationJson("Cancelled")),
    });

    private static HybridParkingBackendClient SignedInClient(RoutedBackend backend, TimeProvider? clock = null) =>
        new(new Factory(backend), new FakeToken("jwt-abc"), NullLogger<HybridParkingBackendClient>.Instance, clock);

    private static ReservationRequest TwoHoursAtNguyenHue() => new(NguyenHueLot.Id, "51K-123.45", DateTimeOffset.Now.AddHours(2), 120);

    [Fact]
    public async Task Creating_a_reservation_lets_the_backend_pick_a_free_slot_and_shows_it_in_vietnam_time()
    {
        // Arrange
        var backend = ReservationService();
        var client = SignedInClient(backend);

        // Act
        var result = await client.CreateReservationAsync("u1", TwoHoursAtNguyenHue(), CancellationToken.None);

        // Assert
        Assert.True(result.Success, result.ErrorMessage);
        var r = result.Value!;
        Assert.Equal(("G-A01", ReservationStatus.PendingPayment, NguyenHueLot.Id, 40000m), (r.SlotCode, r.Status, r.LotId, r.EstimatedFee));
        Assert.Equal(new DateTimeOffset(2026, 11, 5, 18, 0, 0, TimeSpan.FromHours(7)), r.StartTime);
        var post = Assert.Single(backend.Requests, q => q.Method == HttpMethod.Post);
        var body = Assert.Single(backend.Bodies);
        Assert.Contains("\"slotId\":null", body);
        Assert.Contains(NguyenHueGuid, body);
        Assert.Equal("Bearer jwt-abc", post.Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""{"success":true,"data":[]}""")]   // Booking builds before df43cca wrapped the list
    public async Task A_window_without_free_slots_is_refused_before_anything_is_reserved(string availability)
    {
        // Arrange
        var backend = ReservationService(availability: availability);
        var client = SignedInClient(backend);

        // Act
        var result = await client.CreateReservationAsync("u1", TwoHoursAtNguyenHue(), CancellationToken.None);

        // Assert
        Assert.Equal("LOT_FULL", result.ErrorCode);
        Assert.DoesNotContain(backend.Requests, q => q.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task A_backend_business_rule_is_passed_on_with_its_error_code()
    {
        // Arrange
        var conflict = (HttpStatusCode.BadRequest,
            """{"success":false,"message":"Ô đỗ đã có người đặt trong khung giờ này.","errorCode":"SLOT_TIME_CONFLICT","data":null}""");
        var client = SignedInClient(ReservationService(pending: conflict));

        // Act
        var result = await client.CreateReservationAsync("u1", TwoHoursAtNguyenHue(), CancellationToken.None);

        // Assert
        Assert.Equal(("SLOT_TIME_CONFLICT", "Ô đỗ đã có người đặt trong khung giờ này."), (result.ErrorCode, result.ErrorMessage));
    }

    [Fact]
    public async Task An_unpaid_hold_is_cancelled_without_a_refund()
    {
        // Arrange
        var backend = ReservationService();
        var client = SignedInClient(backend);
        var created = await client.CreateReservationAsync("u1", TwoHoursAtNguyenHue(), CancellationToken.None);

        // Act
        var result = await client.CancelReservationAsync("u1", created.Value!.Id, CancellationToken.None);

        // Assert
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((ReservationStatus.Cancelled, 0m), (result.Value!.Reservation.Status, result.Value.RefundAmount));
        Assert.Single(backend.Requests, q => q.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task A_reservation_the_assistant_never_saw_is_not_found()
    {
        // Arrange
        var client = SignedInClient(ReservationService());

        // Act
        var result = await client.PreviewCancellationAsync("u1", 42, CancellationToken.None);

        // Assert
        Assert.Equal("RESERVATION_NOT_FOUND", result.ErrorCode);
    }

    // ── Sprint 4: fee-estimate, dynamic pricing, the car in a lot, money data ──
    private static string FeeEstimate(long fee, long baseFee, long extraHours, long hourlyFee, int nights = 0, long overnightFee = 0, bool grace = false) => $$"""
        {"success":true,"data":{"lotId":"{{NguyenHueGuid}}","totalMinutes":120,"feeVnd":{{fee}},"formattedDuration":"02h 00m",
         "breakdown":{"graceApplied":{{(grace ? "true" : "false")}},"billedMinutes":120,"firstBlockFeeVnd":30000,"extraHours":{{extraHours}},
           "hourlyFeeVnd":{{hourlyFee}},"extendedBlocks":0,"extendedFeeVnd":0,"baseFeeVnd":{{baseFee}},"overnightPeriods":{{nights}},
           "overnightFeeVnd":{{overnightFee}}},
         "pricing":{"hasTariff":true,"graceMinutes":15,"roundingMinutes":15,"firstBlockMinutes":90,"firstBlockPriceVnd":30000,
           "hourlyPriceVnd":10000,"extendedBlockMinutes":720,"extendedBlockPriceVnd":75000,"overnightFeeVnd":50000,
           "overnightStart":"22:00","overnightEnd":"06:00","maxDynamicMultiplier":1.5} } }
        """;

    private static string DynamicPricing(bool active, decimal multiplier = 1.0m, string reason = "None") =>
        $$"""{"success":true,"data":{"active":{{(active ? "true" : "false")}},"multiplier":{{multiplier.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"reason":"{{reason}}","peakStart":"17:00","peakEnd":"19:00","occupancyRate":92.5,"occupancyThresholdPercent":90,"peakWeekdaysOnly":false,"peakMultiplier":1.3,"occupancyMultiplier":1.5,"maxDynamicMultiplier":1.5} }""";

    private static RoutedBackend FeeService(string? feeEstimate, string? dynamicPricing) => new(new()
    {
        ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
        [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
        [$"api/v1/parking-lots/{NguyenHueGuid}/dynamic-pricing"] = dynamicPricing is null ? (HttpStatusCode.InternalServerError, "") : (HttpStatusCode.OK, dynamicPricing),
        ["api/v1/sessions/fee-estimate"] = feeEstimate is null ? (HttpStatusCode.ServiceUnavailable, "") : (HttpStatusCode.OK, feeEstimate)
    });

    [Fact]
    public async Task The_fee_comes_from_the_session_service_with_utc_times()
    {
        // Arrange
        var backend = FeeService(FeeEstimate(40_000, 40_000, 1, 10_000), DynamicPricing(active: false));
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(7));

        // Act
        var quote = await LotClient(backend).EstimateFeeAsync(NguyenHueLot.Id, start, 120, isGuest: true, CancellationToken.None);

        // Assert
        Assert.True(quote.Success);
        Assert.Equal(40_000, quote.Value!.Amount);
        var request = Assert.Single(backend.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("fee-estimate"));
        Assert.Equal($"?lotId={NguyenHueGuid}&entryTime=2026-11-20T01%3A00%3A00Z&exitTime=2026-11-20T03%3A00%3A00Z", request.RequestUri!.Query);
        Assert.Null(request.Headers.Authorization);   // public API
        Assert.Contains("Giá tạm tính, chốt khi thanh toán theo giờ vào/ra thực tế; giờ đông khách giá có thể tăng tối đa 1,5 lần.", quote.Value.Breakdown);
    }

    [Fact]
    public async Task A_stay_starting_now_at_a_raised_lot_keeps_the_backend_total()
    {
        // Arrange: 2 hours crossing 22:00 = 40.000đ time fee + 50.000đ night. Peak pricing is in the Backend's total since 20/11,
        // so the live multiplier is not applied again (plan 27/11, GĐ 2: LIVE-27 counted it twice)
        var backend = FeeService(FeeEstimate(90_000, 40_000, 1, 10_000, nights: 1, overnightFee: 50_000), DynamicPricing(true, 1.5m, "HighOccupancy"));

        // Act
        var quote = await LotClient(backend).EstimateFeeAsync(NguyenHueLot.Id, DateTimeOffset.UtcNow, 120, isGuest: false, CancellationToken.None);
        var lot = await LotClient(backend).GetParkingLotAsync(NguyenHueLot.Id, CancellationToken.None);

        // Assert
        Assert.Equal(90_000, quote.Value!.Amount);
        Assert.Contains("Lúc này bãi đang đông (bãi gần đầy).", quote.Value.Breakdown);
        Assert.Contains("Giá tạm tính, chốt khi thanh toán theo giờ vào/ra thực tế.", quote.Value.Breakdown);
        Assert.Contains("hiện bãi đang tăng giá 1,5 lần (bãi gần đầy)", lot!.PriceNote);
        Assert.Contains("giá tạm tính, chốt khi thanh toán", lot.PriceNote);
    }

    [Fact]
    public async Task A_later_stay_gets_the_cap_not_todays_multiplier()
    {
        // Arrange
        var backend = FeeService(FeeEstimate(40_000, 40_000, 1, 10_000), DynamicPricing(true, 1.5m, "PeakHour"));

        // Act
        var quote = await LotClient(backend).EstimateFeeAsync(NguyenHueLot.Id, DateTimeOffset.UtcNow.AddHours(5), 120, false, CancellationToken.None);

        // Assert
        Assert.Equal(40_000, quote.Value!.Amount);
        Assert.DoesNotContain(quote.Value.Breakdown, b => b.Contains("đang tăng"));
        Assert.Contains(quote.Value.Breakdown, b => b.Contains("tăng tối đa 1,5 lần"));
    }

    [Fact]
    public async Task A_fee_api_failure_says_the_price_is_unavailable_instead_of_guessing()   // real data only, Khôi 28/11
    {
        // Arrange: no dynamic pricing either – nothing is said about a multiplier that was not read
        var backend = FeeService(feeEstimate: null, dynamicPricing: null);
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(7));

        // Act
        var quote = await LotClient(backend).EstimateFeeAsync(NguyenHueLot.Id, start, 120, false, CancellationToken.None);
        var lot = await LotClient(backend).GetParkingLotAsync(NguyenHueLot.Id, CancellationToken.None);

        // Assert
        Assert.False(quote.Success);
        Assert.Equal("PRICE_UNAVAILABLE", quote.ErrorCode);
        Assert.DoesNotContain("đang tăng", lot!.PriceNote);
        Assert.Contains("tăng tối đa 1,5 lần", lot.PriceNote);
    }

    private const string ActiveSession = $$"""
        {"success":true,"data":{"id":"77777777-0000-0000-0000-000000000001","sessionCode":"SES-1","parkingLotId":"{{NguyenHueGuid}}",
         "slotId":"99999999-0000-0000-0000-000000000001","slotCode":"G-A01","status":"Active","entryLicensePlate":"51K12345",
         "entryDate":"11-11-2026","entryTime":"08:00:00","entryFullImageUrl":"data:image/jpeg;base64,AAAA","entryConfidence":0.97,
         "totalDuration":"","totalFeeVnd":0,"entryTimeUtc":"2026-11-11T01:00:00"} }
        """;

    private const string NguyenHueFloors = $$"""{"success":true,"data":[{"id":"88888888-0000-0000-0000-000000000001","floorNumber":0,"name":"Tầng G"}]}""";
    private const string NguyenHueSlots = """
        {"success":true,"data":[{"slotCode":"G-A01","floorId":"88888888-0000-0000-0000-000000000001","zoneName":"A","slotNumber":1,
          "status":"Occupied","slotType":"Standard","isNearElevator":false}]}
        """;

    [Fact]
    public async Task The_users_car_in_a_lot_is_found_by_the_plates_of_their_own_vehicles()
    {
        // Arrange: 51K-123.45 is in Nguyễn Huệ, 59X-000.00 is not in any lot
        var backend = new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
            [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
            ["api/vehicles"] = (HttpStatusCode.OK, NewApiVehicles),
            ["api/v1/sessions/active-lookup?plate=51K-123.45"] = (HttpStatusCode.OK, ActiveSession),
            [$"api/v1/parking-lots/{NguyenHueGuid}/floors"] = (HttpStatusCode.OK, NguyenHueFloors),
            [$"api/v1/slots?lotId={NguyenHueGuid}"] = (HttpStatusCode.OK, NguyenHueSlots),
            ["api/v1/sessions/fee-estimate"] = (HttpStatusCode.OK, FeeEstimate(40_000, 40_000, 1, 10_000))
        });

        // Act
        var sessions = await SignedInClient(backend, new FakeClock()).GetActiveSessionsAsync("u1", CancellationToken.None);

        // Assert
        var s = Assert.Single(sessions);
        Assert.Equal(("51K12345", NguyenHueLot.Id, "Bãi xe Nguyễn Huệ", "Tầng G", "G-A01", 40_000m),
            (s.PlateNumber, s.LotId, s.LotName, s.Floor, s.SlotCode, s.EstimatedFee));
        Assert.Equal(new DateTimeOffset(2026, 11, 11, 8, 0, 0, TimeSpan.FromHours(7)), s.CheckInTime);
        var lookups = backend.Requests.Where(r => r.RequestUri!.AbsolutePath.EndsWith("active-lookup")).ToList();
        Assert.Equal(3, lookups.Count);   // one per vehicle of the user, never another plate
        Assert.All(lookups, r => Assert.Equal("Bearer jwt-abc", r.Headers.Authorization!.ToString()));
    }

    [Fact]
    public async Task A_guest_has_no_car_in_a_lot() =>
        Assert.Empty(await LotClient(ParkingService()).GetActiveSessionsAsync("u1", CancellationToken.None));

    [Fact]
    public async Task Wallet_payments_and_unread_notifications_are_read_with_the_users_token()
    {
        // Arrange
        var backend = new RoutedBackend(new()
        {
            ["api/v1/wallet"] = (HttpStatusCode.OK, """{"success":true,"data":{"id":"w1","balance":125000.00,"currency":"VND","status":"Active"}}"""),
            ["api/v1/payments/history?page=1&pageSize=5"] = (HttpStatusCode.OK, """
                {"success":true,"data":{"items":[
                  {"id":"p1","amount":40000,"status":"Completed","payDate":"2026-11-10T07:30:00","createdAt":"2026-11-10T07:29:00","orderInfo":"MST 0312345678"},
                  {"id":"p2","amount":20000,"status":"Failed","payDate":null,"createdAt":"2026-11-09T02:00:00"}],
                 "totalCount":2,"page":1,"pageSize":5,"totalPages":1}}
                """),
            ["api/v1/notifications/unread-count"] = (HttpStatusCode.OK, """{"success":true,"data":{"count":3}}""")
        });
        var client = SignedInClient(backend);

        // Act
        var balance = await client.GetWalletBalanceAsync("u1", CancellationToken.None);
        var payments = await client.GetRecentPaymentsAsync("u1", 5, CancellationToken.None);
        var unread = await client.GetUnreadNotificationCountAsync("u1", CancellationToken.None);

        // Assert
        Assert.Equal(125_000m, balance);
        Assert.Equal([new PaymentRecord(new DateTimeOffset(2026, 11, 10, 14, 30, 0, TimeSpan.FromHours(7)), 40_000m, "thành công"),
                      new PaymentRecord(new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.FromHours(7)), 20_000m, "thất bại")], payments);
        Assert.Equal(3, unread);
        Assert.All(backend.Requests, r => Assert.Equal("Bearer jwt-abc", r.Headers.Authorization!.ToString()));
    }

    [Fact]
    public async Task A_draft_at_a_raised_lot_shows_what_the_parking_service_charges_for_the_reservation()
    {
        // Arrange: lot raised ×1,5 now, but reservations are charged by ReservationFeeCalculator, without any multiplier
        var backend = new RoutedBackend(new()
        {
            ["api/v1/parking-lots"] = (HttpStatusCode.OK, Lots),
            [$"api/v1/parking-lots/{NguyenHueGuid}/pricing"] = (HttpStatusCode.OK, DefaultPricing),
            [$"api/v1/parking-lots/{NguyenHueGuid}/dynamic-pricing"] = (HttpStatusCode.OK, DynamicPricing(true, 1.5m, "HighOccupancy")),
            ["api/v1/sessions/fee-estimate"] = (HttpStatusCode.OK, FeeEstimate(40_000, 40_000, 1, 10_000)),
            ["api/vehicles"] = (HttpStatusCode.OK, NewApiVehicles),
            ["api/v1/reservations/availability"] = (HttpStatusCode.OK, OneFreeSlot),
            ["api/v1/reservations/pending"] = (HttpStatusCode.Created, ReservationJson("Pending"))
        });
        var client = SignedInClient(backend);
        // 09:00 tomorrow (Vietnam): "now + 5 min" run after 20:00 crossed the 22:00 overnight window and added 50.000đ
        var tomorrow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).Date.AddDays(1).AddHours(9);
        var request = new ReservationRequest(NguyenHueLot.Id, "51K-123.45", new DateTimeOffset(tomorrow, TimeSpan.FromHours(7)), 120);

        // Act
        var draft = await client.ValidateReservationAsync("u1", request, CancellationToken.None);
        var created = await client.CreateReservationAsync("u1", request, CancellationToken.None);

        // Assert: 30.000đ for 90 minutes + one started hour; the hold the Backend creates asks for the same amount
        Assert.Equal(40_000m, draft.Value!.Fee.Amount);
        Assert.Equal(created.Value!.EstimatedFee, draft.Value.Fee.Amount);
        Assert.DoesNotContain(draft.Value.Fee.Breakdown, b => b.Contains("đang tăng"));
        Assert.DoesNotContain(backend.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("fee-estimate"));
    }

    [Theory]
    [InlineData(20, 30_000)]   // a reservation has no grace period: the first block is charged
    [InlineData(150, 40_000)]
    public async Task A_reservation_draft_follows_the_reservation_calculator(int minutes, int expected)
    {
        // Arrange: a 30-minute grace period and an hourly price of 0, which the reservation calculator reads as 10.000đ
        var lot = (await LotClient(ParkingService()).GetParkingLotAsync(NguyenHueLot.Id, CancellationToken.None))!;
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(7));

        // Act
        var fee = LotTariff.ReservationFee(lot, new BackendPricing(30, 15, 90, 30_000, 0, 720, 75_000, 50_000, "22:00", "06:00", 1_600_000, 1.5m), start, minutes);

        // Assert
        Assert.Equal(expected, fee.Amount);
    }

    [Theory]
    [InlineData("51K-123.45", "ev")]    // the VinFast VF8 of NewApiVehicles is electric
    [InlineData("30A-678.90", "car4")]
    public async Task The_reservation_vehicle_type_follows_the_users_vehicle(string plate, string expected)
    {
        // Arrange
        var backend = ReservationService();
        var request = TwoHoursAtNguyenHue() with { PlateNumber = plate };

        // Act
        var result = await SignedInClient(backend).CreateReservationAsync("u1", request, CancellationToken.None);

        // Assert
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains($"\"vehicleType\":\"{expected}\"", Assert.Single(backend.Bodies));
        Assert.Equal("RES-20261104-000001", result.Value!.Code);
    }

    // 26/11: a motorbike was sent as "car4" to a car-only lot; each refusal now names its own reason.
    [Theory]
    [InlineData("59X-000.00", "VEHICLE_TYPE_NOT_ACCEPTED", "chưa nhận xe máy")]
    [InlineData("88A-111.11", "VEHICLE_NOT_OWNED", "xe đã đăng ký: 51K-123.45, 59X-000.00, 30A-678.90")]
    public async Task A_refused_vehicle_names_the_reason_before_anything_is_reserved(string plate, string code, string reason)
    {
        // Arrange
        var backend = ReservationService();

        // Act
        var result = await SignedInClient(backend).CreateReservationAsync("u1", TwoHoursAtNguyenHue() with { PlateNumber = plate }, CancellationToken.None);

        // Assert
        Assert.Equal(code, result.ErrorCode);
        Assert.Contains(reason, result.ErrorMessage);
        Assert.Empty(backend.Bodies);
    }

    [Fact]
    public async Task A_rate_limited_read_reports_the_backend_reason_not_a_system_error()
    {
        // Arrange: the Gateway's limiter answers 400 RATE_LIMITED
        var backend = new RoutedBackend(new()
        {
            ["api/vehicles"] = (HttpStatusCode.BadRequest,
                """{"success":false,"message":"Thao tác quá nhanh. Vui lòng thử lại sau ít phút.","errorCode":"RATE_LIMITED","data":null}""")
        });

        // Act
        var error = await Assert.ThrowsAsync<BackendRejectedException>(() => SignedInClient(backend).GetUserVehiclesAsync("u1", CancellationToken.None));

        // Assert
        Assert.Equal("RATE_LIMITED", error.ErrorCode);
        Assert.Contains("Thao tác quá nhanh", error.Message);
    }

    [Fact]
    public async Task An_internal_looking_backend_message_stays_a_generic_failure()
    {
        var backend = new RoutedBackend(new()
        {
            ["api/vehicles"] = (HttpStatusCode.BadRequest, """{"success":false,"message":"Invalid column vehicle_owner_id","errorCode":"SQL"}""")
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => SignedInClient(backend).GetUserVehiclesAsync("u1", CancellationToken.None));
    }

    [Fact]
    public async Task An_unknown_availability_shape_is_a_failure_not_a_full_lot()
    {
        var backend = ReservationService(availability: """{"success":true,"data":{"slots":[]}}""");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SignedInClient(backend).CreateReservationAsync("u1", TwoHoursAtNguyenHue(), CancellationToken.None));
    }

    [Fact]
    public async Task Validate_reservation_with_unowned_plate_omits_foreign_plate_and_lists_owned_plates()
    {
        var client = SignedInClient(ReservationService());

        var result = await client.ValidateReservationAsync("u1", TwoHoursAtNguyenHue() with { PlateNumber = "59A-222.22" }, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("VEHICLE_NOT_OWNED", result.ErrorCode);
        Assert.DoesNotContain("59A-222.22", result.ErrorMessage);
        Assert.Contains("51K-123.45", result.ErrorMessage);
    }

    [Fact]
    public async Task Create_monthly_pass_and_mock_validate_with_unowned_plate_do_not_echo_foreign_plate()
    {
        var client = SignedInClient(ReservationService());
        var pass = await client.CreateMonthlyPassAsync("u1",
            new MonthlyPassRequest(NguyenHueLot.Id, "Random", "59A-222.22", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)), 1),
            CancellationToken.None);
        var mock = await Mock.ValidateReservationAsync("user001",
            new ReservationRequest(1, "59A-222.22", DateTimeOffset.Now.AddHours(2), 120), CancellationToken.None);

        Assert.Equal("VEHICLE_NOT_OWNED", pass.ErrorCode);
        Assert.DoesNotContain("59A-222.22", pass.ErrorMessage);
        Assert.Equal("VEHICLE_NOT_OWNED", mock.ErrorCode);
        Assert.DoesNotContain("59A-222.22", mock.ErrorMessage);
    }
}
