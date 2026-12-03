using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Infrastructure.Backend.Http;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.UnitTests;

public class BackendLotsTests
{
    private sealed class MutableToken(string? value) : IUserAccessToken
    {
        public string? Current { get; set; } = value;
    }

    private sealed class SequencedHttp(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            return respond(request, Requests.Count);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://gateway.test/") };
    }

    private static BackendLot MakeBackendLot(
        Guid? id = null, string code = "lot-a", string name = "Bãi A", string address = "1 Đường X, Quận 1, TP.HCM",
        bool is24Hours = true, string? openTime = null, string? closeTime = null, string status = "Open", bool isActive = true,
        List<string>? amenities = null, List<string>? vehicleTypes = null, BackendSlotStats? slots = null) =>
        new(id ?? Guid.NewGuid(), code, name, address, "Mô tả", 10.77, 106.70, status, isActive, is24Hours, openTime, closeTime,
            null, false, amenities, vehicleTypes, slots);

    private static BackendPricing MakePricing(
        int grace = 15, int rounding = 15, int firstMin = 90, long firstPrice = 30_000, long hourly = 10_000,
        int extMin = 720, long extPrice = 75_000, long overnight = 50_000, decimal maxMult = 1.5m) =>
        new(grace, rounding, firstMin, firstPrice, hourly, extMin, extPrice, overnight, "22:00", "06:00", 1_600_000, maxMult);

    // ── BackendDynamicPricing & LotIds ──

    [Theory]
    [InlineData(true, 1.5, "PeakHour", true, "giờ cao điểm")]
    [InlineData(true, 1.3, "HighOccupancy", true, "bãi gần đầy")]
    [InlineData(true, 1.5, "PeakHourAndHighOccupancy", true, "giờ cao điểm, bãi gần đầy")]
    [InlineData(true, 1.2, null, true, "bãi đông khách")]
    [InlineData(true, 1.0, "PeakHour", false, "giờ cao điểm")]
    [InlineData(false, 1.5, "PeakHour", false, "giờ cao điểm")]
    public void Dynamic_pricing_raises_and_reason_text_cover_all_cases(
        bool active, decimal multiplier, string? reason, bool expectedRaises, string expectedText)
    {
        var dp = new BackendDynamicPricing(active, multiplier, reason);
        Assert.Equal(expectedRaises, dp.Raises);
        Assert.Equal(expectedText, dp.ReasonText);
    }

    [Fact]
    public void Lot_ids_keep_nguyen_hue_fixed_and_assign_sequential_ids_idempotently()
    {
        var ids = new LotIds();
        var nhGuid = Guid.NewGuid();
        var otherGuid = Guid.NewGuid();

        Assert.Equal(NguyenHueLot.Id, ids.For(MakeBackendLot(nhGuid, code: NguyenHueLot.Code)));
        Assert.Equal(NguyenHueLot.Id, ids.For(MakeBackendLot(nhGuid, code: NguyenHueLot.Code)));
        var otherId = ids.For(MakeBackendLot(otherGuid, code: "other"));
        Assert.Equal(NguyenHueLot.Id + 1, otherId);
        Assert.Equal(otherGuid, ids.GuidOf(otherId));
        Assert.Equal(otherId, ids.IdOf(otherGuid));
        Assert.Null(ids.GuidOf(999_999));
        Assert.Null(ids.IdOf(Guid.NewGuid()));
    }

    // ── BackendLotMapper ──

    [Theory]
    [InlineData("68A Nguyễn Huệ, P. Bến Nghé, Quận 1, TP. Hồ Chí Minh", "TP. Hồ Chí Minh – Quận 1")]
    [InlineData("12 Đường 1, Quận 1", null)]
    [InlineData("", null)]
    public void Area_parses_city_and_district_when_three_parts_exist(string address, string? expected) =>
        Assert.Equal(expected, BackendLotMapper.Area(address));

    [Theory]
    [InlineData(2, "2")]
    [InlineData(1.5, "1,5")]
    [InlineData(1.25, "1,25")]
    public void Factor_formats_with_vietnamese_decimal_comma(decimal multiplier, string expected) =>
        Assert.Equal(expected, BackendLotMapper.Factor(multiplier));

    [Theory]
    [InlineData(true, "06:00", "22:00", "Open", true, 3, true)]       // 24/7
    [InlineData(false, "06:00", "22:00", "Open", true, 6, true)]      // normal open start
    [InlineData(false, "06:00", "22:00", "Open", true, 22, false)]    // normal close boundary
    [InlineData(false, "22:00", "06:00", "Open", true, 23, true)]     // overnight crossing midnight
    [InlineData(false, "22:00", "06:00", "Open", true, 2, true)]
    [InlineData(false, "22:00", "06:00", "Open", true, 6, false)]
    [InlineData(false, "22:00", "06:00", "Open", true, 12, false)]
    [InlineData(false, "bad", "22:00", "Open", true, 12, true)]       // unparseable hours → open
    [InlineData(true, null, null, "Closed", true, 12, false)]
    [InlineData(true, null, null, "Open", false, 12, false)]
    public void Mapper_evaluates_operating_hours_and_active_status(
        bool is24h, string? open, string? close, string status, bool active, int vnHour, bool expectedOpen)
    {
        var lot = MakeBackendLot(is24Hours: is24h, openTime: open, closeTime: close, status: status, isActive: active);
        var now = new DateTimeOffset(2026, 11, 20, vnHour, 0, 0, TimeSpan.FromHours(7));

        var info = BackendLotMapper.ToLotInfo(lot, 1, null, [], now);

        Assert.Equal(expectedOpen, info.IsOpenNow);
    }

    [Fact]
    public void Mapper_handles_zero_first_block_zero_charging_slots_duplicate_vehicle_types_and_no_surge()
    {
        var lot = MakeBackendLot(
            is24Hours: false, openTime: null, closeTime: "22:00",
            vehicleTypes: ["Car", "SUV", "Motorbike", "Car"],
            slots: new BackendSlotStats(10, 5));
        var pricing = MakePricing(firstMin: 0, overnight: 0, maxMult: 1m);

        var info = BackendLotMapper.ToLotInfo(lot, 1, pricing, [], DateTimeOffset.Now, chargingSlots: (0, 0));

        Assert.Equal(0m, info.HourlyRate);
        Assert.Equal("24/7", info.OperatingHours);
        Assert.False(info.HasEvCharging);
        Assert.Null(info.FreeChargingSlots);
        Assert.Equal([VehicleCategories.Car, VehicleCategories.Motorbike], info.VehicleTypes);
        Assert.DoesNotContain("tăng", info.PriceNote);
        Assert.StartsWith("không thu thêm phí qua đêm", info.OvernightNote);
    }

    // ── LotTariff ──

    [Fact]
    public void Lot_tariff_reservation_fee_uses_defaults_for_zero_or_negative_terms_but_keeps_zero_overnight()
    {
        var lot = BackendLotMapper.ToLotInfo(MakeBackendLot(), 1, null, [], DateTimeOffset.Now);
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(7));
        var zeroTerms = new BackendPricing(30, 0, 0, 0, 0, 0, 0, 0, "22:00", "06:00", 0, 1m);
        var negOvernight = zeroTerms with { OvernightFee = -1 };

        Assert.Equal(30_000m, LotTariff.ReservationFee(lot, zeroTerms, start, 20).Amount);
        Assert.Equal(40_000m, LotTariff.ReservationFee(lot, zeroTerms, start.AddHours(14), 120).Amount);   // 22:00–00:00, OvernightFee stays 0
        Assert.Equal(90_000m, LotTariff.ReservationFee(lot, negOvernight, start.AddHours(14), 120).Amount); // -1 → 50.000đ overnight default
    }

    [Fact]
    public void Lot_tariff_calculate_clamps_duration_and_omits_optional_lines_when_disabled()
    {
        var lot = BackendLotMapper.ToLotInfo(MakeBackendLot(), 1, null, [], DateTimeOffset.Now);
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(7));
        var pricing = MakePricing(grace: 5, rounding: 0, extMin: 0, overnight: 0, maxMult: 1m);

        var clamped = LotTariff.Calculate(lot, pricing, start, 0);
        Assert.Equal(0m, clamped.Amount);

        var longStay = LotTariff.Calculate(lot, pricing, start, 25 * 60);
        Assert.Equal(30_000m + 23 * 10_000m, longStay.Amount);
        Assert.DoesNotContain(longStay.Breakdown, b => b.Contains("qua đêm"));
        Assert.DoesNotContain(longStay.Breakdown, b => b.Contains("tăng tối đa"));
    }

    [Fact]
    public void Lot_tariff_from_estimate_handles_grace_extended_blocks_surge_rounding_and_zero_base()
    {
        var lot = BackendLotMapper.ToLotInfo(MakeBackendLot(), 1, null, [], DateTimeOffset.Now);
        var pricing = new BackendFeePricing(true, 15, 90, 30_000, 10_000, 720, 75_000, 0, "22:00", "06:00", 1m);

        var grace = LotTariff.FromEstimate(lot,
            new BackendFeeEstimate(0, new BackendFeeBreakdown(true, 0, 0, 0, 0, 0, 0, 0, 0), pricing), 10, null);
        Assert.Equal(0m, grace.Amount);
        Assert.Single(grace.Breakdown);

        // The Backend's total is kept even with a live multiplier: peak pricing is already in it (plan 27/11, GĐ 2)
        var surge = new BackendDynamicPricing(true, 1.25m, "PeakHour");
        var extended = LotTariff.FromEstimate(lot,
            new BackendFeeEstimate(105_000, new BackendFeeBreakdown(false, 30_000, 0, 0, 1, 75_000, 30_000, 0, 0), pricing),
            25 * 60, surge);
        Assert.Equal(105_000m, extended.Amount);
        Assert.Contains(extended.Breakdown, b => b.Contains("Gửi quá 24 giờ"));
        Assert.Contains("Lúc này bãi đang đông (giờ cao điểm).", extended.Breakdown);

        // BaseFeeVnd == 0 with active surge does not rewrite amount
        var zeroBase = LotTariff.FromEstimate(lot,
            new BackendFeeEstimate(50_000, new BackendFeeBreakdown(false, 0, 0, 0, 0, 0, 0, 1, 50_000), pricing with { OvernightFeeVnd = 50_000 }),
            60, surge);
        Assert.Equal(50_000m, zeroBase.Amount);
        Assert.DoesNotContain(zeroBase.Breakdown, b => b.Contains("đang tăng giá"));
    }

    [Fact]
    public void Peak_surcharge_lines_add_up_to_the_backend_total()   // LIVE-27: total 116.000đ, lines summed to 110.000đ
    {
        var lot = BackendLotMapper.ToLotInfo(MakeBackendLot(), 1, null, [], DateTimeOffset.Now);
        var pricing = new BackendFeePricing(true, 15, 90, 30_000, 10_000, 720, 75_000, 0, "22:00", "06:00", 1m);
        var breakdown = new BackendFeeBreakdown(false, 30_000, 8, 80_000, 0, 0, 110_000, 0, 0, 6_000, 120);
        BackendPeakLine[] lines = [new("Giờ cao điểm 17:00–19:00 (T2 23/11)", 120, 1.2m, 6_000)];

        var inside = LotTariff.FromEstimate(lot, new BackendFeeEstimate(116_000, breakdown, pricing, lines), 9 * 60, null);
        var bare = LotTariff.FromEstimate(lot, new BackendFeeEstimate(116_000, breakdown, pricing), 9 * 60, null);
        var outside = LotTariff.FromEstimate(lot,
            new BackendFeeEstimate(110_000, breakdown with { PeakSurchargeVnd = 0, PeakMinutes = 0 }, pricing, []), 9 * 60, null);

        Assert.Equal(116_000m, inside.Amount);
        Assert.Contains("Phụ phí giờ cao điểm 17:00–19:00 (T2 23/11) (120 phút, hệ số 1,2): +6.000đ", inside.Breakdown);
        Assert.Contains("Phụ phí giờ cao điểm (120 phút): +6.000đ", bare.Breakdown);   // no lines sent → one total line
        Assert.Equal(110_000m, outside.Amount);
        Assert.DoesNotContain(outside.Breakdown, b => b.Contains("Phụ phí"));
    }

    [Fact]
    public void A_reservation_quote_is_shown_with_its_peak_surcharge()
    {
        var lot = BackendLotMapper.ToLotInfo(MakeBackendLot(), 1, null, [], DateTimeOffset.Now);
        var p = new BackendPricing(0, 15, 90, 30_000, 10_000, 720, 75_000, 50_000, "22:00", "06:00", 1_500_000);

        var fee = LotTariff.FromReservationQuote(lot,
            new BackendReservationQuote(46_000, 40_000, 6_000, 0, 120, 0, [new("Giờ cao điểm 17:00–19:00 (T2 23/11)", 120, 1.2m, 6_000)]), p, 180);

        Assert.Equal(46_000m, fee.Amount);
        Assert.Equal(["Tiền gửi theo bảng giá: 40.000đ", "Phụ phí giờ cao điểm 17:00–19:00 (T2 23/11) (120 phút, hệ số 1,2): +6.000đ",
            "Đây là số tiền đặt chỗ hệ thống sẽ thu (đã gồm phụ phí giờ cao điểm nếu có)."], fee.Breakdown);
    }

    [Theory]
    [InlineData("2026-11-20T10:00:00+07:00", "2026-11-20T10:00:00+07:00", "22:00", "06:00", 0)]   // exit <= entry
    [InlineData("2026-11-20T06:00:00+07:00", "2026-11-20T08:00:00+07:00", "22:00", "06:00", 0)]   // entry == windowEnd
    [InlineData("2026-11-20T00:30:00+07:00", "2026-11-20T01:30:00+07:00", "01:00", "05:00", 1)]   // same-day window (start <= end)
    [InlineData("2026-11-19T16:00:00Z", "2026-11-19T17:00:00Z", null, null, 1)]                   // 23:00–00:00 VN time with null bounds
    public void Overnight_windows_handles_same_day_boundaries_and_utc(string entry, string exit, string? from, string? to, int expected) =>
        Assert.Equal(expected, LotTariff.OvernightWindows(DateTimeOffset.Parse(entry), DateTimeOffset.Parse(exit), from, to));

    // ── HybridParkingBackendClient additional HTTP paths ──

    private const string Lot1Guid = "356ddfb6-8a11-469b-af6a-9f092b92c9a0";
    private const string Lot2Guid = "11111111-2222-3333-4444-555555555555";
    private const string ResGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private static string PageJson(int page, int totalPages, string guid, string code, string name, string vehicleType = "Car") => $$$"""
        {"success":true,"data":{"items":[
          {"id":"{{{guid}}}","code":"{{{code}}}","name":"{{{name}}}","address":"1 Đường A, Q1, TP.HCM","latitude":10.77,"longitude":106.70,
           "status":"Open","isActive":true,"is24Hours":true,"isCovered":true,"amenities":[],"supportedVehicleTypes":["{{{vehicleType}}}"],
           "slots":{"total":20,"available":5}}
        ],"page":{{{page}}},"totalPages":{{{totalPages}}}}}
        """;

    private const string PricingJson = """
        {"success":true,"data":{"graceMinutes":15,"roundingMinutes":15,"firstBlockMinutes":90,"firstBlockPrice":30000,"hourlyPrice":10000,
         "extendedBlockMinutes":720,"extendedBlockPrice":75000,"overnightFee":50000,"overnightStart":"22:00","overnightEnd":"06:00",
         "monthlyFee":1500000,"maxDynamicMultiplier":1.5}}
        """;

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData("2.20", true)]
    [InlineData("null", false)]
    [InlineData("0", false)]
    public async Task Hybrid_maps_the_optional_height_limit_from_gateway_lots(string jsonValue, bool hasLimit)
    {
        var page = PageJson(1, 1, Lot1Guid, "lot-a", "Bãi xe nhiều tầng A")
            .Replace("\"slots\":", $"\"heightLimitMeters\":{jsonValue},\"slots\":", StringComparison.Ordinal);
        var handler = new SequencedHttp((req, _) => req.RequestUri!.AbsolutePath == "/api/v1/parking-lots"
            ? Json(page)
            : Json("", HttpStatusCode.NotFound));
        var client = new HybridParkingBackendClient(new Factory(handler), new MutableToken(null), NullLogger<HybridParkingBackendClient>.Instance);

        var lot = Assert.Single(await client.GetParkingLotsAsync(CancellationToken.None));

        Assert.Equal(hasLimit ? 2.20m : null, lot.HeightLimitMeters);
    }

    [Fact]
    public async Task Hybrid_loads_multi_page_parking_lots_and_throws_when_data_is_null()
    {
        var handler = new SequencedHttp((req, _) =>
        {
            var pq = req.RequestUri!.PathAndQuery.TrimStart('/');
            return pq switch
            {
                "api/v1/parking-lots?page=1&pageSize=50" => Json(PageJson(1, 2, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH")),
                "api/v1/parking-lots?page=2&pageSize=50" => Json(PageJson(2, 2, Lot2Guid, "lot-2", "Bãi 2")),
                _ when pq.EndsWith("/pricing") => Json(PricingJson),
                _ => Json("""{"data":[]}""")
            };
        });
        var client = new HybridParkingBackendClient(new Factory(handler), new MutableToken(null), NullLogger<HybridParkingBackendClient>.Instance);

        var lots = await client.GetParkingLotsAsync(CancellationToken.None);

        Assert.Equal(["Bãi NH", "Bãi 2"], lots.Select(l => l.Name));

        var emptyClient = new HybridParkingBackendClient(
            new Factory(new SequencedHttp((_, _) => Json("""{"success":true,"data":null}"""))),
            new MutableToken(null), NullLogger<HybridParkingBackendClient>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => emptyClient.GetParkingLotsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Hybrid_estimate_fee_rejects_invalid_duration_and_notes_active_surge_on_fallback()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new SequencedHttp((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            return path switch
            {
                "api/v1/parking-lots" => Json(PageJson(1, 1, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH")),
                $"api/v1/parking-lots/{Lot1Guid}/pricing" => Json(PricingJson),
                $"api/v1/parking-lots/{Lot1Guid}/dynamic-pricing" => Json("""{"data":{"active":true,"multiplier":1.5,"reason":"PeakHour"}}"""),
                "api/v1/sessions/fee-estimate" => Json("", HttpStatusCode.ServiceUnavailable),
                _ => Json("""{"data":[]}""")
            };
        });
        var client = new HybridParkingBackendClient(new Factory(handler), new MutableToken(null), NullLogger<HybridParkingBackendClient>.Instance);

        Assert.Equal("INVALID_DURATION", (await client.EstimateFeeAsync(NguyenHueLot.Id, now, 0, false, CancellationToken.None)).ErrorCode);
        Assert.Equal("INVALID_DURATION", (await client.EstimateFeeAsync(NguyenHueLot.Id, now, 7 * 24 * 60 + 1, false, CancellationToken.None)).ErrorCode);

        var quote = await client.EstimateFeeAsync(NguyenHueLot.Id, now, 120, false, CancellationToken.None);
        Assert.Equal("PRICE_UNAVAILABLE", quote.ErrorCode);   // never Navi's own number (real data only, Khôi 28/11)
    }

    [Fact]
    public async Task Hybrid_active_session_survives_slot_and_fee_lookup_errors()
    {
        var handler = new SequencedHttp((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            return path switch
            {
                "api/vehicles" => Json("""{"data":[{"licensePlate":"51K-123.45","vehicleType":"Car","engineType":"gas/oil","isActive":true}]}"""),
                "api/v1/sessions/mine/active" => Json($$$"""{"data":[{"licensePlate":"51K-123.45","lotId":"{{{Lot1Guid}}}","slotCode":"G-A01","entryDate":"20-11-2026","entryTime":"08:00:00","durationMinutes":60}]}"""),
                "api/v1/parking-lots" => Json(PageJson(1, 1, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH")),
                _ when path.EndsWith("/pricing") => Json(PricingJson),
                $"api/v1/parking-lots/{Lot1Guid}/floors" => Json("", HttpStatusCode.InternalServerError),
                _ => Json("""{"data":[]}""")
            };
        });
        var client = new HybridParkingBackendClient(new Factory(handler), new MutableToken("jwt"), NullLogger<HybridParkingBackendClient>.Instance);

        var sessions = await client.GetActiveSessionsAsync("u1", CancellationToken.None);

        var session = Assert.Single(sessions);
        Assert.Equal(0m, session.EstimatedFee);   // the fee estimate failed: no number rather than a made-up one
        Assert.Equal("", session.Floor);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(7)), session.CheckInTime);
    }

    [Fact]
    public async Task Hybrid_wallet_payments_and_notifications_handle_statuses_and_missing_data()
    {
        var handler = new SequencedHttp((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            return path switch
            {
                "api/v1/payments/history" => Json("""
                    {"data":{"items":[
                      {"amount":10000,"status":"Pending","payDate":null,"createdAt":"2026-11-10T00:00:00"},
                      {"amount":20000,"status":"Canceled","payDate":null,"createdAt":"2026-11-10T01:00:00"},
                      {"amount":30000,"status":"Expired","payDate":null,"createdAt":"2026-11-10T02:00:00"},
                      {"amount":40000,"status":"Mystery","payDate":null,"createdAt":"2026-11-10T03:00:00"}
                    ],"page":1,"totalPages":1}}
                    """),
                _ => Json("""{"data":null}""")
            };
        });
        var client = new HybridParkingBackendClient(new Factory(handler), new MutableToken("jwt"), NullLogger<HybridParkingBackendClient>.Instance);

        var payments = await client.GetRecentPaymentsAsync("u1", 5, CancellationToken.None);
        Assert.Equal(["đang xử lý", "đã huỷ", "hết hạn", "không rõ"], payments.Select(p => p.Status));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetWalletBalanceAsync("u1", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetUnreadNotificationCountAsync("u1", CancellationToken.None));
    }

    [Theory]
    [InlineData("Pending", ReservationStatus.PendingPayment, false, true)]
    [InlineData("Confirmed", ReservationStatus.Confirmed, true, false)]
    [InlineData("Cancelled", ReservationStatus.Cancelled, false, false)]
    [InlineData("Expired", ReservationStatus.Expired, false, false)]
    [InlineData("Completed", ReservationStatus.Completed, true, false)]
    public async Task Hybrid_get_user_reservations_maps_every_status_and_returns_empty_for_guest(
        string backendStatus, string expectedStatus, bool expectedPaid, bool hasHold)
    {
        var token = new MutableToken(null);
        var handler = new SequencedHttp((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            return path switch
            {
                "api/v1/reservations/active" => Json($$$"""
                    {"data":{"id":"{{{ResGuid}}}","reservationCode":"RES-1","parkingLotId":"{{{Lot1Guid}}}","slotId":"{{{Lot2Guid}}}","slotCode":"A1",
                     "plateNumber":"51K-123.45","vehicleType":"car4","startTime":"2026-11-20T08:00:00","endTime":"2026-11-20T10:00:00",
                     "holdExpiresAt":"2026-11-20T07:15:00","remainingHoldSeconds":900,"status":"{{{backendStatus}}}","totalAmount":40000}}
                    """),
                "api/v1/parking-lots" => Json(PageJson(1, 1, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH")),
                _ when path.EndsWith("/pricing") => Json(PricingJson),
                _ => Json("""{"data":[]}""")
            };
        });
        var client = new HybridParkingBackendClient(new Factory(handler), token, NullLogger<HybridParkingBackendClient>.Instance);

        Assert.Empty(await client.GetUserReservationsAsync("u1", CancellationToken.None));

        token.Current = "jwt";
        var res = Assert.Single(await client.GetUserReservationsAsync("u1", CancellationToken.None));
        Assert.Equal(expectedStatus, res.Status);
        Assert.Equal(expectedPaid, res.IsPaid);
        Assert.Equal(hasHold, res.HoldExpiresAt is not null);
    }

    [Fact]
    public async Task Hybrid_reads_one_recent_reservation_page_with_the_current_user_token()
    {
        var token = new MutableToken(null);
        var handler = new SequencedHttp((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/reservations/mine" => Json($$$"""
                {"data":{"items":[{"id":"{{{ResGuid}}}","reservationCode":"RES-20261203-000001","parkingLotId":"{{{Lot1Guid}}}",
                  "slotId":"{{{Lot2Guid}}}","slotCode":"A1","plateNumber":"51K-123.45","vehicleType":"car4",
                  "startTime":"2026-12-03T08:00:00","endTime":"2026-12-03T10:00:00","holdExpiresAt":"2026-12-03T07:15:00",
                  "remainingHoldSeconds":0,"status":"Cancelled","totalAmount":40000}],"page":1,"pageSize":5,"totalCount":102}}
                """),
            "/api/v1/reservations/active" => Json("""{"data":null}"""),
            "/api/v1/parking-lots" => Json(PageJson(1, 1, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH")),
            _ => Json("", HttpStatusCode.NotFound)
        });
        var client = new HybridParkingBackendClient(new Factory(handler), token, NullLogger<HybridParkingBackendClient>.Instance);

        Assert.Empty(await client.GetRecentReservationsAsync("u1", 5, CancellationToken.None));
        Assert.Empty(handler.Requests);

        token.Current = "jwt";
        var recent = Assert.Single(await client.GetRecentReservationsAsync("u1", 5, CancellationToken.None));

        Assert.Equal("RES-20261203-000001", recent.Code);
        Assert.Equal(ReservationStatus.Cancelled, recent.Status);
        Assert.Null(recent.HoldExpiresAt);
        var request = Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath == "/api/v1/reservations/mine");
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("?page=1&pageSize=5", request.RequestUri!.Query);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("jwt", request.Headers.Authorization.Parameter);

        Assert.Empty(await client.GetUserReservationsAsync("u1", CancellationToken.None));
        Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath == "/api/v1/reservations/active");
    }

    [Fact]
    public async Task Hybrid_searches_only_the_current_users_reservations_and_ignores_partial_code_matches()
    {
        const string code = "RES-20261203-000001";
        var token = new MutableToken(null);
        var handler = new SequencedHttp((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath == "/api/v1/parking-lots")
                return Json(PageJson(1, 1, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH"));
            if (uri.AbsolutePath != "/api/v1/reservations/mine") return Json("", HttpStatusCode.NotFound);
            if (uri.Query.Contains("%26", StringComparison.Ordinal)) return Json("""{"data":{"items":[],"totalPages":0}}""");

            var secondPage = uri.Query.StartsWith("?page=2&", StringComparison.Ordinal);
            var returnedCode = secondPage && req.Headers.Authorization?.Parameter == "driver-token" ? code : code + "0";
            return Json($$$"""
                {"data":{"items":[{"id":"{{{ResGuid}}}","reservationCode":"{{{returnedCode}}}","parkingLotId":"{{{Lot1Guid}}}",
                  "slotId":"{{{Lot2Guid}}}","slotCode":"A1","plateNumber":"51K-123.45","vehicleType":"car4",
                  "startTime":"2026-12-03T08:00:00","endTime":"2026-12-03T10:00:00","holdExpiresAt":"2026-12-03T07:15:00",
                  "remainingHoldSeconds":0,"status":"Cancelled","totalAmount":40000}],"totalPages":2}}
                """);
        });
        var client = new HybridParkingBackendClient(new Factory(handler), token, NullLogger<HybridParkingBackendClient>.Instance);

        Assert.Null(await client.FindReservationByCodeAsync("driver", code, CancellationToken.None));
        Assert.Empty(handler.Requests);

        token.Current = "driver-token";
        var mine = await client.FindReservationByCodeAsync("driver", code.ToLowerInvariant(), CancellationToken.None);
        Assert.Equal(code, mine!.Code);
        Assert.Equal(ReservationStatus.Cancelled, mine.Status);
        var ownSearches = handler.Requests.Where(r => r.RequestUri!.AbsolutePath == "/api/v1/reservations/mine").ToList();
        Assert.Equal([$"?page=1&pageSize=50&search={code}", $"?page=2&pageSize=50&search={code}"], ownSearches.Select(r => r.RequestUri!.Query));
        Assert.All(ownSearches, r => Assert.Equal("Bearer", r.Headers.Authorization?.Scheme));
        Assert.All(ownSearches, r => Assert.Equal("driver-token", r.Headers.Authorization?.Parameter));

        token.Current = "other-token";
        Assert.Null(await client.FindReservationByCodeAsync("other", code, CancellationToken.None));
        Assert.Null(await client.FindReservationByCodeAsync("other", code + "&status=all", CancellationToken.None));
        Assert.EndsWith($"&search={code}%26STATUS%3DALL", handler.Requests[^1].RequestUri!.Query);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath == "/api/v1/reservations/active");
    }

    [Fact]
    public async Task Hybrid_validate_reservation_covers_all_local_checks_and_motorbike_code_and_send_failures()
    {
        var token = new MutableToken(null);
        var future = DateTimeOffset.UtcNow.AddHours(2);
        var mode = "empty_vehicles";
        var handler = new SequencedHttp((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            return path switch
            {
                "api/v1/parking-lots" => Json(PageJson(1, 1, Lot1Guid, "bai-xe-nguyen-hue", "Bãi NH",
                    vehicleType: mode is "moto_ok" or "no_tariff" ? "Motorbike" : "Car")),
                $"api/v1/parking-lots/{Lot1Guid}/pricing" => mode == "no_tariff"
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(PricingJson),
                "api/vehicles" => Json(mode == "empty_vehicles"
                    ? """{"data":[]}"""
                    : """{"data":[{"licensePlate":"59X-123.45","vehicleType":"Motorbike","engineType":"gas/oil","isActive":true}]}"""),
                "api/v1/reservations/availability" => Json("""[{"slotCode":"M1"}]"""),
                "api/v1/reservations/quote" => Json("""{"success":true,"data":{"totalAmount":40000,"baseAmount":40000}}"""),
                "api/v1/reservations/pending" => mode == "500"
                    ? Json("", HttpStatusCode.InternalServerError)
                    : mode == "empty_400"
                        ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new ByteArrayContent([]) }
                        : Json($$$"""
                            {"success":true,"data":{"id":"{{{ResGuid}}}","reservationCode":"RES-2","parkingLotId":"{{{Lot1Guid}}}","slotId":"{{{Lot2Guid}}}","slotCode":"M1",
                             "plateNumber":"59X-123.45","vehicleType":"moto","startTime":"2026-11-20T08:00:00","endTime":"2026-11-20T10:00:00",
                             "holdExpiresAt":"2026-11-20T07:15:00","remainingHoldSeconds":900,"status":"Confirmed","totalAmount":40000}}
                            """),
                $"api/v1/reservations/{ResGuid}" => Json($$$"""
                    {"success":true,"data":{"id":"{{{ResGuid}}}","reservationCode":"RES-2","parkingLotId":"{{{Lot1Guid}}}","slotId":"{{{Lot2Guid}}}","slotCode":"M1",
                     "plateNumber":"59X-123.45","vehicleType":"moto","startTime":"2026-11-20T08:00:00","endTime":"2026-11-20T10:00:00",
                     "holdExpiresAt":"2026-11-20T07:15:00","remainingHoldSeconds":900,"status":"Confirmed","totalAmount":40000}}
                    """),
                _ => Json("""{"data":[]}""")
            };
        });
        var client = new HybridParkingBackendClient(new Factory(handler), token, NullLogger<HybridParkingBackendClient>.Instance);

        Assert.Equal("DURATION_TOO_SHORT", (await client.ValidateReservationAsync("u1", new(1, "59X-123.45", future, 15), CancellationToken.None)).ErrorCode);
        Assert.Equal("DURATION_TOO_LONG", (await client.ValidateReservationAsync("u1", new(1, "59X-123.45", future, 7 * 24 * 60 + 1), CancellationToken.None)).ErrorCode);
        Assert.Equal("START_IN_PAST", (await client.ValidateReservationAsync("u1", new(1, "59X-123.45", DateTimeOffset.UtcNow.AddMinutes(-20), 60), CancellationToken.None)).ErrorCode);
        Assert.Equal("LOGIN_REQUIRED", (await client.ValidateReservationAsync("u1", new(1, "59X-123.45", future, 60), CancellationToken.None)).ErrorCode);

        token.Current = "jwt";
        Assert.Equal("LOT_NOT_FOUND", (await client.ValidateReservationAsync("u1", new(999, "59X-123.45", future, 60), CancellationToken.None)).ErrorCode);
        var noCars = await client.ValidateReservationAsync("u1", new(NguyenHueLot.Id, "59X-123.45", future, 60), CancellationToken.None);
        Assert.Equal("VEHICLE_NOT_OWNED", noCars.ErrorCode);
        Assert.Contains("chưa đăng ký xe nào", noCars.ErrorMessage);

        mode = "no_tariff";
        var clientNoTariff = new HybridParkingBackendClient(new Factory(handler), token, NullLogger<HybridParkingBackendClient>.Instance);
        Assert.Equal("NO_TARIFF", (await clientNoTariff.ValidateReservationAsync("u1", new(NguyenHueLot.Id, "59X-123.45", future, 60), CancellationToken.None)).ErrorCode);

        mode = "moto_ok";
        var clientMoto = new HybridParkingBackendClient(new Factory(handler), token, NullLogger<HybridParkingBackendClient>.Instance);
        var created = await clientMoto.CreateReservationAsync("u1", new(NguyenHueLot.Id, "59X-123.45", future, 60), CancellationToken.None);
        Assert.True(created.Success);
        Assert.Contains("\"vehicleType\":\"moto\"", handler.Bodies.Last());

        // Confirmed reservation cannot be cancelled
        var preview = await clientMoto.PreviewCancellationAsync("u1", created.Value!.Id, CancellationToken.None);
        Assert.Equal("RESERVATION_NOT_CANCELLABLE", preview.ErrorCode);

        // Token cleared after reservation seen → SendForResultAsync returns LOGIN_REQUIRED
        token.Current = null;
        Assert.Equal("LOGIN_REQUIRED", (await clientMoto.PreviewCancellationAsync("u1", created.Value.Id, CancellationToken.None)).ErrorCode);

        token.Current = "jwt";
        mode = "empty_400";
        var empty400 = await clientMoto.CreateReservationAsync("u1", new(NguyenHueLot.Id, "59X-123.45", future, 60), CancellationToken.None);
        Assert.Equal("HTTP_400", empty400.ErrorCode);

        mode = "500";
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            clientMoto.CreateReservationAsync("u1", new(NguyenHueLot.Id, "59X-123.45", future, 60), CancellationToken.None));
    }
}
