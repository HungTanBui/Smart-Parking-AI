using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.Infrastructure.Backend.Http;

/// <summary>
/// Real data only: what the Backend (through the API Gateway) serves, nothing made up.
/// Real today: the signed-in user's profile (Identity, GET /api/user/profile) and vehicles (Vehicle service, GET /api/vehicles, or the older
/// GET /api/user/vehicle/my-vehicles),
/// and the lots (Parking service: GET /api/v1/parking-lots with their spot counts, GET …/{id}/pricing for the tariff, the floors
/// from GET /api/v1/slots/facility-info?lotId=), and reservations (GET /api/v1/reservations/active|availability|{id},
/// POST …/pending, PATCH …/{id}/cancel).
/// No Backend API yet (general policies, sessions, account) → BackendFeatureUnavailableException:
/// ToolRegistry turns it into NOT_AVAILABLE and the assistant says the feature is not ready. Add the API call here when the Backend has it.
/// A Backend failure is thrown too: ToolRegistry turns it into BACKEND_ERROR and the assistant tells the user to try again.
/// </summary>
public sealed class HybridParkingBackendClient(IHttpClientFactory http, IUserAccessToken token, ILogger<HybridParkingBackendClient> logger)
    : IParkingBackendClient
{
    private static readonly TimeSpan LotsMaxAge = TimeSpan.FromSeconds(15);     // spot counts change all the time
    private static readonly TimeSpan PricingMaxAge = TimeSpan.FromMinutes(5);   // a tariff change takes effect at a set time anyway
    private const int MaxFeeEstimateMinutes = 72 * 60;
    private const int LotsPageSize = 50;   // the lot API rejects more (GetParkingLotsQueryValidator.MaxPageSize)
    public const string HttpClientName = "backend";

    private readonly LotIds _ids = new();
    private readonly SemaphoreSlim _lotsGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset At, BackendPricing? Pricing)> _pricing = new();
    private (DateTimeOffset At, IReadOnlyList<ParkingLotInfo> Lots, Dictionary<int, BackendPricing> Pricing)? _lots;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<UserProfile?> GetProfileAsync(string userId, CancellationToken ct)
    {
        if (token.Current is not { } bearer) return null;   // guest: no Identity user to ask about

        var body = await GetAsync<ApiEnvelope<BackendProfile>>("api/user/profile", bearer, ct);
        return body?.Data is { } p ? new UserProfile(p.FullName ?? "", p.PhoneNumber, p.Email ?? "") : null;
    }

    private sealed record ApiEnvelope<T>(T? Data);
    private sealed record BackendProfile(string? FullName, string? PhoneNumber, string? Email);

    public async Task<IReadOnlyList<VehicleInfo>> GetUserVehiclesAsync(string userId, CancellationToken ct)
    {
        if (token.Current is not { } bearer) return [];   // guest: the tool asks them to sign in before it gets here

        // New Vehicle API (feature/vehicle-service): GET api/vehicles → {data:[…]}. 404 = the Gateway still routes only the old one.
        // shortcut: the old-API fallback exists while develop has only api/user/vehicle/my-vehicles, remove it once vehicle-service is merged.
        List<BackendVehicle> vehicles;
        using (var response = await SendAsync("api/vehicles", bearer, ct))
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
                vehicles = await GetAsync<List<BackendVehicle>>("api/user/vehicle/my-vehicles", bearer, ct) ?? [];
            else
            {
                response.EnsureSuccessStatusCode();
                vehicles = (await response.Content.ReadFromJsonAsync<ApiEnvelope<List<BackendVehicle>>>(Json, ct))?.Data ?? [];
            }
        }

        return vehicles.Where(v => v.IsActive).Select(v => new VehicleInfo(
            v.LicensePlate,
            VehicleCategories.FromVehicleType(v.VehicleType ?? "car"),   // the old API has no type: it registers cars only
            v.VehicleBrand ?? "",
            v.VehicleModel ?? "",
            v.VehicleColor ?? "",
            v.EngineType is "ev" or "electric")).ToList();
    }

    /// <param name="bearer">The user's JWT (the Backend reads the user from it); null for public data such as lots.</param>
    private async Task<HttpResponseMessage> SendAsync(string path, string? bearer, CancellationToken ct, HttpMethod? method = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
        // The user's token was refused: an expired or ended session, not a Backend failure
        if (bearer is not null && response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new BackendSessionExpiredException();
        }
        return response;
    }

    private async Task<T?> GetAsync<T>(string path, string? bearer, CancellationToken ct)
    {
        using var response = await SendAsync(path, bearer, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    private sealed record BackendVehicle(
        string LicensePlate, string? EngineType, string? VehicleBrand, string? VehicleModel, string? VehicleColor, bool IsActive = true,
        string? VehicleType = null);

    // ── Lots: the Parking service's lot API ──
    public async Task<IReadOnlyList<NearbyLot>> SearchNearbyLotsAsync(GeoPoint origin, double radiusKm, CancellationToken ct) =>
        (await LotsAsync(ct)).Lots
        .Select(l => new NearbyLot(l, GeoMath.DistanceKm(origin.Latitude, origin.Longitude, l.Latitude, l.Longitude)))
        .Where(n => n.DistanceKm <= radiusKm)
        .OrderBy(n => n.DistanceKm)
        .ToList();

    public async Task<IReadOnlyList<ParkingLotInfo>> GetParkingLotsAsync(CancellationToken ct) => (await LotsAsync(ct)).Lots;

    public async Task<ParkingLotInfo?> GetParkingLotAsync(int lotId, CancellationToken ct) =>
        (await LotsAsync(ct)).Lots.FirstOrDefault(l => l.Id == lotId);

    public async Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct)
    {
        var (lots, pricing) = await LotsAsync(ct);
        if (lots.FirstOrDefault(l => l.Id == lotId) is not { } lot)
            return BackendResult<FeeQuote>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{lotId}.");
        if (durationMinutes is <= 0 or > MaxFeeEstimateMinutes)
            return BackendResult<FeeQuote>.Fail("INVALID_DURATION", "Thời lượng ước tính phải từ 1 phút đến 72 giờ.");
        return pricing.TryGetValue(lotId, out var tariff)
            ? BackendResult<FeeQuote>.Ok(LotTariff.Calculate(lot, tariff, start, durationMinutes))
            : BackendResult<FeeQuote>.Fail("NO_TARIFF", $"{lot.Name} chưa có bảng giá trên hệ thống.");
    }

    /// <summary>Every active lot with its tariff, cached for a few seconds: one chat turn asks for lots several times.</summary>
    private async Task<(IReadOnlyList<ParkingLotInfo> Lots, Dictionary<int, BackendPricing> Pricing)> LotsAsync(CancellationToken ct)
    {
        if (_lots is { } cached && DateTimeOffset.UtcNow - cached.At < LotsMaxAge) return (cached.Lots, cached.Pricing);
        await _lotsGate.WaitAsync(ct);
        try
        {
            if (_lots is { } fresh && DateTimeOffset.UtcNow - fresh.At < LotsMaxAge) return (fresh.Lots, fresh.Pricing);

            var backendLots = new List<BackendLot>();
            for (var page = 1; ; page++)
            {
                var body = await GetAsync<ApiEnvelope<BackendPage<BackendLot>>>($"api/v1/parking-lots?page={page}&pageSize={LotsPageSize}", null, ct);
                var data = body?.Data ?? throw new InvalidOperationException("parking-lots returned no data");
                backendLots.AddRange(data.Items);
                if (page >= data.TotalPages || data.Items.Count == 0) break;
            }

            var tariffsTask = Task.WhenAll(backendLots.Select(l => PricingAsync(l.Id, ct)));
            var floorsTask = Task.WhenAll(backendLots.Select(l => FloorsAsync(l, ct)));
            var chargingTask = Task.WhenAll(backendLots.Select(l => ChargingSlotsAsync(l, ct)));
            var tariffs = await tariffsTask;
            var floors = await floorsTask;
            var charging = await chargingTask;
            var now = DateTimeOffset.UtcNow;
            var lots = backendLots.Select((l, i) => BackendLotMapper.ToLotInfo(l, _ids.For(l), tariffs[i], floors[i], now, charging[i])).ToList();
            var pricing = lots.Select((l, i) => (l.Id, Tariff: tariffs[i]))
                .Where(x => x.Tariff is not null).ToDictionary(x => x.Id, x => x.Tariff!);

            _lots = (now, lots, pricing);
            return (lots, pricing);
        }
        finally
        {
            _lotsGate.Release();
        }
    }

    /// <summary>The tariff in force; null when the lot has none (404). Other failures are thrown like any Backend failure.</summary>
    private async Task<BackendPricing?> PricingAsync(Guid lotId, CancellationToken ct)
    {
        if (_pricing.TryGetValue(lotId, out var cached) && DateTimeOffset.UtcNow - cached.At < PricingMaxAge) return cached.Pricing;
        using var response = await SendAsync($"api/v1/parking-lots/{lotId}/pricing", null, ct);
        BackendPricing? pricing = null;
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
            pricing = (await response.Content.ReadFromJsonAsync<ApiEnvelope<BackendPricing>>(Json, ct))?.Data;
        }
        _pricing[lotId] = (DateTimeOffset.UtcNow, pricing);
        return pricing;
    }

    /// <summary>
    /// Free spots per floor of a lot that has its slot layout. A failure leaves the floors out instead of failing the search:
    /// the lot's own count and price are still right.
    /// </summary>
    private async Task<IReadOnlyList<FloorAvailability>> FloorsAsync(BackendLot lot, CancellationToken ct)
    {
        if (lot.Slots is not { Total: > 0 }) return [];
        try
        {
            var info = (await GetAsync<ApiEnvelope<BackendFacility>>($"api/v1/slots/facility-info?lotId={lot.Id}", null, ct))?.Data;
            return info?.Floors?.Select(f => new FloorAvailability(f.Name, f.AvailableSlots, f.TotalSlots)).ToList() ?? [];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fetch the floors of {Lot} from the Backend; showing it without them", lot.Code);
            return [];
        }
    }

    /// <summary>
    /// EV charging slots of a lot (total, free) from its slot layout: the amenity list can miss them (Lot2 seed: lot B has 10 charging
    /// slots and no "EvCharging"), and the free count answers "còn ô sạc không". Null when unknown; a failure leaves it out.
    /// </summary>
    private async Task<(int Total, int Free)?> ChargingSlotsAsync(BackendLot lot, CancellationToken ct)
    {
        if (lot.Slots is not { Total: > 0 }) return null;
        try
        {
            var slots = (await GetAsync<ApiEnvelope<List<BackendSlot>>>($"api/v1/slots?lotId={lot.Id}", null, ct))?.Data ?? [];
            var charging = slots.Where(s => s.SlotType == BackendSlotType.EV).ToList();
            return (charging.Count, charging.Count(s => s.Status == BackendSlotStatus.Available));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fetch the slots of {Lot} from the Backend; EV charging from its amenities only", lot.Code);
            return null;
        }
    }

    private sealed record BackendFacility(int AvailableSlots, List<BackendFloor>? Floors);
    private sealed record BackendFloor(string Name, int TotalSlots, int AvailableSlots);

    /// <summary>Live slots (GET /api/v1/slots?lotId=) joined with the lot's floors for the floor number and name. Not cached: a spot suggestion must be current.</summary>
    public async Task<IReadOnlyList<LotSlot>> GetLotSlotsAsync(int lotId, CancellationToken ct)
    {
        await LotsAsync(ct);   // assigns the numeric ids
        if (_ids.GuidOf(lotId) is not { } guid) return [];

        var floorsTask = GetAsync<ApiEnvelope<List<BackendFloorRef>>>($"api/v1/parking-lots/{guid}/floors", null, ct);
        var slotsTask = GetAsync<ApiEnvelope<List<BackendSlot>>>($"api/v1/slots?lotId={guid}", null, ct);
        var floors = ((await floorsTask)?.Data ?? []).ToDictionary(f => f.Id);
        return ((await slotsTask)?.Data ?? [])
            .Where(s => floors.ContainsKey(s.FloorId))
            .Select(s => new LotSlot(s.SlotCode, floors[s.FloorId].FloorNumber, floors[s.FloorId].Name, s.ZoneName, s.SlotNumber,
                (LotSlotType)(int)s.SlotType, s.Status == BackendSlotStatus.Available, s.IsNearElevator))
            .ToList();
    }

    // Mirrors of the Backend SlotStatus / SlotType: Sprint 3 sends them as strings ("Available", "EV"), older builds as numbers.
    // The string converter reads both, so a Backend on either side of that change keeps working.
    [JsonConverter(typeof(JsonStringEnumConverter<BackendSlotStatus>))]
    private enum BackendSlotStatus { Available, Reserved, Occupied, Maintenance, Unavailable }

    [JsonConverter(typeof(JsonStringEnumConverter<BackendSlotType>))]
    private enum BackendSlotType { Standard, VIP, Handicap, EV, SubscriptionOnly }   // same order as LotSlotType

    private sealed record BackendFloorRef(Guid Id, int FloorNumber, string Name);
    private sealed record BackendSlot(string SlotCode, Guid FloorId, string ZoneName, int SlotNumber, BackendSlotStatus Status, BackendSlotType SlotType, bool IsNearElevator);

    // ── No Backend API yet → say so (the feature names are shown to the user) ──
    public Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct) => throw new BackendFeatureUnavailableException("quy định chung của hệ thống");
    public Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct) => throw new BackendFeatureUnavailableException("tìm xe đang gửi");
    public Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct) => throw new BackendFeatureUnavailableException("tài khoản, vé tháng và hoá đơn");
    // ── Reservations: the Parking service's reservation API (US-4.1 pending hold, task 23 slot availability) ──
    private const int MinBookingMinutes = 30, MaxBookingMinutes = 24 * 60;   // SRS 3.4.2
    private readonly ConcurrentDictionary<Guid, int> _reservationIds = new();
    private readonly ConcurrentDictionary<int, Guid> _reservationGuids = new();
    private int _nextReservationId;

    public async Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct)
    {
        if (token.Current is not { } bearer) return [];
        var body = await GetAsync<ApiEnvelope<BackendReservation>>("api/v1/reservations/active", bearer, ct);
        return body?.Data is { } r ? [await ToReservationInfoAsync(r, ct)] : [];
    }

    public async Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct)
    {
        if (request.DurationMinutes < MinBookingMinutes)
            return BackendResult<ReservationDraft>.Fail("DURATION_TOO_SHORT", "Thời lượng đặt chỗ tối thiểu là 30 phút.");
        if (request.DurationMinutes > MaxBookingMinutes)
            return BackendResult<ReservationDraft>.Fail("DURATION_TOO_LONG", "Thời lượng đặt chỗ tối đa là 24 giờ.");
        if (request.StartTime < DateTimeOffset.UtcNow.AddMinutes(-10))   // the Backend's own tolerance
            return BackendResult<ReservationDraft>.Fail("START_IN_PAST", "Thời gian bắt đầu đã qua.");
        if (token.Current is not { } bearer)
            return BackendResult<ReservationDraft>.Fail("LOGIN_REQUIRED", "Bạn cần đăng nhập để đặt chỗ.");

        var (lots, _) = await LotsAsync(ct);
        if (lots.FirstOrDefault(l => l.Id == request.LotId) is not { } lot || _ids.GuidOf(lot.Id) is not { } lotGuid)
            return BackendResult<ReservationDraft>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{request.LotId}.");

        var vehicle = (await GetUserVehiclesAsync(userId, ct)).FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, request.PlateNumber));
        if (vehicle is null)
            return BackendResult<ReservationDraft>.Fail("VEHICLE_NOT_OWNED", $"Biển số {request.PlateNumber} không có trong danh sách xe đã đăng ký của bạn.");

        var end = request.StartTime.AddMinutes(request.DurationMinutes);
        var free = await GetAsync<ApiEnvelope<List<JsonElement>>>(
            $"api/v1/reservations/availability?lotId={lotGuid}&startTime={Utc(request.StartTime)}&endTime={Utc(end)}", bearer, ct);
        if (free?.Data is not { Count: > 0 })
            return BackendResult<ReservationDraft>.Fail("LOT_FULL", $"{lot.Name} không còn ô trống trong khung giờ này.");

        var fee = await EstimateFeeAsync(lot.Id, request.StartTime, request.DurationMinutes, isGuest: false, ct);
        return fee.Success
            ? BackendResult<ReservationDraft>.Ok(new ReservationDraft(lot, vehicle.PlateNumber, request.StartTime, end, fee.Value!))
            : BackendResult<ReservationDraft>.Fail(fee.ErrorCode!, fee.ErrorMessage!);
    }

    public async Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct)
    {
        // Re-validate: the lot may have filled up since the draft was shown
        var draft = await ValidateReservationAsync(userId, request, ct);
        if (!draft.Success) return BackendResult<ReservationInfo>.Fail(draft.ErrorCode!, draft.ErrorMessage!);

        var d = draft.Value!;
        var body = new
        {
            ParkingLotId = _ids.GuidOf(d.Lot.Id),
            SlotId = (Guid?)null,   // the Backend picks the first free slot
            d.PlateNumber,
            VehicleType = "car4",
            StartTime = d.StartTime.UtcDateTime,
            EndTime = d.EndTime.UtcDateTime
        };
        var result = await SendForResultAsync<BackendReservation>("api/v1/reservations/pending", HttpMethod.Post, body, ct);
        return result.Success
            ? BackendResult<ReservationInfo>.Ok(await ToReservationInfoAsync(result.Value!, ct))
            : BackendResult<ReservationInfo>.Fail(result.ErrorCode!, result.ErrorMessage!);
    }

    public async Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct)
    {
        if (!_reservationGuids.TryGetValue(reservationId, out var guid))
            return BackendResult<CancellationQuote>.Fail("RESERVATION_NOT_FOUND", $"Không tìm thấy đặt chỗ #{reservationId} trong tài khoản của bạn.");

        var found = await SendForResultAsync<BackendReservation>($"api/v1/reservations/{guid}", HttpMethod.Get, null, ct);
        if (!found.Success) return BackendResult<CancellationQuote>.Fail(found.ErrorCode!, found.ErrorMessage!);

        var info = await ToReservationInfoAsync(found.Value!, ct);
        // The Backend cancels only unpaid holds, so there is never a refund to quote
        return info.Status == ReservationStatus.PendingPayment
            ? BackendResult<CancellationQuote>.Ok(new CancellationQuote(info, 0, 0, "Đặt chỗ chưa thanh toán nên không phát sinh hoàn tiền."))
            : BackendResult<CancellationQuote>.Fail("RESERVATION_NOT_CANCELLABLE", "Chỉ có thể hủy lượt đặt chỗ khi đang ở trạng thái chờ thanh toán.");
    }

    public async Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct)
    {
        var quote = await PreviewCancellationAsync(userId, reservationId, ct);
        if (!quote.Success) return quote;

        var cancelled = await SendForResultAsync<BackendReservation>(
            $"api/v1/reservations/{_reservationGuids[reservationId]}/cancel", HttpMethod.Patch, null, ct);
        return cancelled.Success
            ? BackendResult<CancellationQuote>.Ok(quote.Value! with { Reservation = await ToReservationInfoAsync(cancelled.Value!, ct) })
            : BackendResult<CancellationQuote>.Fail(cancelled.ErrorCode!, cancelled.ErrorMessage!);
    }

    /// <summary>A user call whose 4xx answer is a business rule (slot taken, already has a hold...) to show, not a failure.</summary>
    private async Task<BackendResult<T>> SendForResultAsync<T>(string path, HttpMethod method, object? body, CancellationToken ct) where T : class
    {
        if (token.Current is not { } bearer) return BackendResult<T>.Fail("LOGIN_REQUIRED", "Bạn cần đăng nhập để đặt chỗ.");

        using var response = await SendAsync(path, bearer, ct, method, body);
        if ((int)response.StatusCode >= 500) response.EnsureSuccessStatusCode();
        var envelope = response.Content.Headers.ContentLength == 0 ? null : await response.Content.ReadFromJsonAsync<ApiResult<T>>(Json, ct);
        return response.IsSuccessStatusCode && envelope?.Data is { } data
            ? BackendResult<T>.Ok(data)
            : BackendResult<T>.Fail(envelope?.ErrorCode ?? $"HTTP_{(int)response.StatusCode}", envelope?.Message ?? "Hệ thống từ chối yêu cầu đặt chỗ.");
    }

    private async Task<ReservationInfo> ToReservationInfoAsync(BackendReservation r, CancellationToken ct)
    {
        var id = _reservationIds.GetOrAdd(r.Id, guid =>
        {
            var next = Interlocked.Increment(ref _nextReservationId);
            _reservationGuids[next] = guid;
            return next;
        });
        await LotsAsync(ct);   // fills the lot id map
        var lotId = _ids.IdOf(r.ParkingLotId) ?? 0;
        var lotName = (await GetParkingLotAsync(lotId, ct))?.Name ?? "Bãi đỗ";
        var status = r.Status switch
        {
            "Pending" => ReservationStatus.PendingPayment,
            "Confirmed" => ReservationStatus.Confirmed,
            "Cancelled" => ReservationStatus.Cancelled,
            "Expired" => ReservationStatus.Expired,
            _ => ReservationStatus.Completed
        };
        var isPaid = status is ReservationStatus.Confirmed or ReservationStatus.Completed;
        return new ReservationInfo(id, r.PlateNumber, lotId, lotName, r.SlotCode, Vn(r.StartTime), Vn(r.EndTime),
            status == ReservationStatus.PendingPayment ? Vn(r.HoldExpiresAt) : null, status, isPaid, r.TotalAmount);
    }

    // The Parking service stores and returns UTC without an offset
    private static DateTimeOffset Vn(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(VietnamTime.Offset);
    private static string Utc(DateTimeOffset t) => Uri.EscapeDataString(t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));

    private sealed record ApiResult<T>(T? Data, string? ErrorCode, string? Message);
    private sealed record BackendReservation(
        Guid Id, string ReservationCode, Guid ParkingLotId, Guid SlotId, string SlotCode, string PlateNumber, string VehicleType,
        DateTime StartTime, DateTime EndTime, DateTime HoldExpiresAt, int RemainingHoldSeconds, string Status, long TotalAmount);
}
