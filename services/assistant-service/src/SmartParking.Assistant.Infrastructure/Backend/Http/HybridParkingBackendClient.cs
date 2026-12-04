using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SmartParking.Assistant.Application.Assistant;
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
/// Fees come from the Session service (GET /api/v1/sessions/fee-estimate) with the lot's dynamic pricing (GET …/{id}/dynamic-pricing),
/// the car in a lot from GET /api/v1/sessions/active-lookup, and the user's wallet, payments and unread notifications from the
/// Payment and Notification services.
/// No Backend API yet (general policies, account summary) → BackendFeatureUnavailableException:
/// ToolRegistry turns it into NOT_AVAILABLE and the assistant says the feature is not ready. Add the API call here when the Backend has it.
/// A Backend failure is thrown too: ToolRegistry turns it into BACKEND_ERROR and the assistant tells the user to try again.
/// </summary>
public sealed class HybridParkingBackendClient(
    IHttpClientFactory http, IUserAccessToken token, ILogger<HybridParkingBackendClient> logger, TimeProvider? clock = null)
    : IParkingBackendClient
{
    private static readonly TimeSpan LotsMaxAge = TimeSpan.FromSeconds(15);     // spot counts change all the time
    private static readonly TimeSpan PricingMaxAge = TimeSpan.FromMinutes(5);   // a tariff change takes effect at a set time anyway
    // Floors, charging slots and surge cost one call per lot each: refreshed with the 15 s lot list, a few chat turns went past the
    // Gateway's 100 requests / minute per IP (live 11/11/2026: 393 calls for 4 turns, the user got "Thao tác quá nhanh")
    private static readonly TimeSpan LotDetailsMaxAge = TimeSpan.FromMinutes(1);
    private const int MaxFeeEstimateMinutes = 7 * 24 * 60;
    private const int LotsPageSize = 50;   // the lot API rejects more (GetParkingLotsQueryValidator.MaxPageSize)
    public const string HttpClientName = "backend";

    private readonly LotIds _ids = new();
    private readonly SemaphoreSlim _lotsGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset At, BackendPricing? Pricing)> _pricing = new();
    private readonly ConcurrentDictionary<(Guid Lot, string Kind), (DateTimeOffset At, object? Value)> _details = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Current Vietnam time from the injected clock, shifted like <see cref="VietnamTime.Now"/> by <see cref="VietnamTime.TravelTo"/>.</summary>
    private DateTimeOffset Now => _clock.GetUtcNow().Add(VietnamTime.Skew).ToOffset(VietnamTime.Offset);
    private LotCache? _lots;

    private sealed record LotCache(
        DateTimeOffset At, IReadOnlyList<ParkingLotInfo> Lots, Dictionary<int, BackendPricing> Pricing, Dictionary<int, BackendDynamicPricing> Dynamic);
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
                await EnsureOkAsync(response, ct);
                vehicles = (await response.Content.ReadFromJsonAsync<ApiEnvelope<List<BackendVehicle>>>(Json, ct))?.Data ?? [];
            }
        }

        return vehicles.Where(v => v.IsActive).Select(v => new VehicleInfo(
            v.LicensePlate,
            VehicleCategories.FromVehicleType(v.VehicleType ?? "car"),   // the old API has no type: it registers cars only
            UntrustedText.Clean(v.VehicleBrand, VehicleFieldMaxLength),
            UntrustedText.Clean(v.VehicleModel, VehicleFieldMaxLength),
            UntrustedText.Clean(v.VehicleColor, VehicleFieldMaxLength),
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
        await EnsureOkAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    /// <summary>A 4xx with a message in the Backend envelope (RATE_LIMITED, VALIDATION_ERROR...) is a reason for the user, not an outage.</summary>
    private const int MaxUserReasonLength = 200;

    // The user types these; 40 fits any real brand, model or colour name
    private const int VehicleFieldMaxLength = 40;

    private static async Task EnsureOkAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is >= 400 and < 500 && response.StatusCode != HttpStatusCode.NotFound)
        {
            ApiResult<JsonElement>? body = null;
            try { body = await response.Content.ReadFromJsonAsync<ApiResult<JsonElement>>(Json, ct); }
            catch (JsonException) { /* not the Backend envelope: fall through to the generic failure */ }
            // Only a short, plain reason reaches the user; anything that looks internal stays a generic failure
            if (body?.Message is { Length: > 0 and <= MaxUserReasonLength } message && !ReplyGuard.LeaksInternals(message))
                throw new BackendRejectedException(body.ErrorCode ?? $"HTTP_{status}", message);
        }
        response.EnsureSuccessStatusCode();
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

    /// <summary>
    /// The Session service's quote, plus the lot's dynamic multiplier when the stay starts now. If that API fails, Navi's own
    /// calculation from the tariff, which says it is only an estimate.
    /// </summary>
    /// <param name="lotId">Assistant-side lot id.</param>
    /// <param name="start">When the stay starts; only a start close to now (from the injected clock) gets today's multiplier.</param>
    /// <param name="durationMinutes">Length of the stay in minutes (1 minute to 7 days).</param>
    /// <param name="isGuest">Whether the driver is not signed in.</param>
    /// <param name="ct">Cancellation token for the backend calls.</param>
    /// <returns>The fee quote, or a failure code (unknown lot, invalid duration, no tariff).</returns>
    public async Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct)
    {
        var cache = await LotsAsync(ct);
        if (cache.Lots.FirstOrDefault(l => l.Id == lotId) is not { } lot || _ids.GuidOf(lotId) is not { } guid)
            return BackendResult<FeeQuote>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{lotId}.");
        if (durationMinutes is <= 0 or > MaxFeeEstimateMinutes)
            return BackendResult<FeeQuote>.Fail("INVALID_DURATION", "Thời lượng ước tính phải từ 1 phút đến 7 ngày.");
        if (!cache.Pricing.TryGetValue(lotId, out var tariff))   // the API would quote its default tariff, which the lot never set
            return BackendResult<FeeQuote>.Fail("NO_TARIFF", $"{lot.Name} chưa có bảng giá trên hệ thống.");

        // shortcut: the multiplier is locked when the car enters, so only a stay starting now gets today's; a later stay gets the cap
        // wording. Upgrade when the Backend can tell the multiplier of a future time.
        var now = Now;   // the service clock (follows VietnamTime.TravelTo in data generation)
        var surge = start >= now.AddMinutes(-5) && start <= now.AddMinutes(15) ? cache.Dynamic.GetValueOrDefault(lotId) : null;
        try
        {
            var estimate = (await GetAsync<ApiEnvelope<BackendFeeEstimate>>(
                $"api/v1/sessions/fee-estimate?lotId={guid}&entryTime={Utc(start)}&exitTime={Utc(start.AddMinutes(durationMinutes))}", null, ct))?.Data
                ?? throw new InvalidOperationException("fee-estimate returned no data");
            return BackendResult<FeeQuote>.Ok(LotTariff.FromEstimate(lot, estimate, durationMinutes, surge));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            // Real data only (Khôi 28/11): no number of Navi's own when the Backend cannot quote
            logger.LogWarning(ex, "Fee estimate of {Lot} failed", lot.Code);
            return BackendResult<FeeQuote>.Fail(PriceUnavailable, PriceUnavailableMessage);
        }
    }

    public async Task<BackendResult<MonthlyPassQuote>> GetMonthlyPassQuoteAsync(int lotId, string planType, DateOnly start, int months, CancellationToken ct)
    {
        var cache = await LotsAsync(ct);
        if (cache.Lots.FirstOrDefault(l => l.Id == lotId) is not { } lot || _ids.GuidOf(lotId) is not { } guid)
            return BackendResult<MonthlyPassQuote>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{lotId}.");
        try
        {
            var q = (await GetAsync<ApiEnvelope<BackendSubscriptionQuote>>(
                $"api/v1/subscriptions/quote?lotId={guid}&planType={planType}&startDate={start:yyyy-MM-dd}&months={months}", null, ct))?.Data
                ?? throw new InvalidOperationException("subscriptions/quote returned no data");
            return BackendResult<MonthlyPassQuote>.Ok(new MonthlyPassQuote(lot.Id, lot.Name, q.PlanType, DateOnly.FromDateTime(q.StartDate),
                DateOnly.FromDateTime(q.EndDate), q.Months, q.MonthlyFee, q.TotalAmount, q.RemainingRandomQuota));
        }
        catch (BackendRejectedException ex) { return BackendResult<MonthlyPassQuote>.Fail(ex.ErrorCode, ex.Message); }
    }

    public async Task<BackendResult<MonthlyPassInfo>> CreateMonthlyPassAsync(string userId, MonthlyPassRequest request, CancellationToken ct)
    {
        var lots = await GetParkingLotsAsync(ct);
        if (lots.FirstOrDefault(l => l.Id == request.LotId) is not { } lot || _ids.GuidOf(lot.Id) is not { } guid)
            return BackendResult<MonthlyPassInfo>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{request.LotId}.");
        var vehicle = (await GetUserVehiclesAsync(userId, ct)).FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, request.PlateNumber));
        if (vehicle is null)
            // Never echo an unowned plate back to the user.
            return BackendResult<MonthlyPassInfo>.Fail("VEHICLE_NOT_OWNED", "Biển số này chưa có trong danh sách xe của bạn.");
        var body = new
        {
            ParkingLotId = guid,
            request.PlanType,
            SlotId = (Guid?)null,   // the Backend assigns a fixed slot itself
            PlateNumber = vehicle.PlateNumber,
            VehicleType = vehicle switch { { IsElectric: true } => "ev", { VehicleType: VehicleCategories.Motorbike } => "moto", _ => "car4" },
            StartDate = request.StartDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            request.Months
        };
        var result = await SendForResultAsync<BackendSubscription>("api/v1/subscriptions", HttpMethod.Post, body, ct);
        if (!result.Success) return BackendResult<MonthlyPassInfo>.Fail(result.ErrorCode!, result.ErrorMessage!);
        var s = result.Value!;
        return BackendResult<MonthlyPassInfo>.Ok(new MonthlyPassInfo(s.SubscriptionCode, s.ParkingLotName ?? lot.Name, s.PlanType,
            DateOnly.FromDateTime(s.StartDate), DateOnly.FromDateTime(s.EndDate), s.TotalAmount, new DateTimeOffset(DateTime.SpecifyKind(s.HoldExpiresAt, DateTimeKind.Utc))));
    }

    private sealed record BackendSubscription(string SubscriptionCode, string? ParkingLotName, string PlanType, DateTime StartDate, DateTime EndDate,
        long TotalAmount, DateTime HoldExpiresAt);

    private sealed record BackendSubscriptionQuote(string PlanType, DateTime StartDate, DateTime EndDate, int Months, long MonthlyFee,
        long TotalAmount, int? RemainingRandomQuota);

    /// <summary>Every active lot with its tariff, cached for a few seconds: one chat turn asks for lots several times.</summary>
    private async Task<LotCache> LotsAsync(CancellationToken ct)
    {
        if (_lots is { } cached && _clock.GetUtcNow() - cached.At < LotsMaxAge) return cached;
        await _lotsGate.WaitAsync(ct);
        try
        {
            if (_lots is { } fresh && _clock.GetUtcNow() - fresh.At < LotsMaxAge) return fresh;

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
            // Only a lot whose tariff allows a multiplier can be raised: the others need no call
            var dynamic = await Task.WhenAll(backendLots.Select((l, i) =>
                tariffs[i] is { MaxDynamicMultiplier: > 1 } ? DynamicPricingAsync(l, ct) : Task.FromResult<BackendDynamicPricing?>(null)));
            var floors = await floorsTask;
            var charging = await chargingTask;
            var now = _clock.GetUtcNow();
            var lots = backendLots.Select((l, i) => BackendLotMapper.ToLotInfo(l, _ids.For(l), tariffs[i], floors[i], now, charging[i], dynamic[i])).ToList();
            var pricing = lots.Select((l, i) => (l.Id, Tariff: tariffs[i]))
                .Where(x => x.Tariff is not null).ToDictionary(x => x.Id, x => x.Tariff!);
            var surges = lots.Select((l, i) => (l.Id, Dynamic: dynamic[i]))
                .Where(x => x.Dynamic is not null).ToDictionary(x => x.Id, x => x.Dynamic!);

            return (_lots = new LotCache(now, lots, pricing, surges));
        }
        finally
        {
            _lotsGate.Release();
        }
    }

    /// <summary>The tariff in force; null when the lot has none (404). Other failures are thrown like any Backend failure.</summary>
    private async Task<BackendPricing?> PricingAsync(Guid lotId, CancellationToken ct)
    {
        if (_pricing.TryGetValue(lotId, out var cached) && _clock.GetUtcNow() - cached.At < PricingMaxAge) return cached.Pricing;
        using var response = await SendAsync($"api/v1/parking-lots/{lotId}/pricing", null, ct);
        BackendPricing? pricing = null;
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            await EnsureOkAsync(response, ct);
            pricing = (await response.Content.ReadFromJsonAsync<ApiEnvelope<BackendPricing>>(Json, ct))?.Data;
        }
        _pricing[lotId] = (_clock.GetUtcNow(), pricing);
        return pricing;
    }

    /// <summary>A per-lot detail read less than <see cref="LotDetailsMaxAge"/> ago. Failures are never stored, so they are retried.</summary>
    private bool CachedDetail<T>(Guid lot, string kind, out T value)
    {
        if (_details.TryGetValue((lot, kind), out var hit) && _clock.GetUtcNow() - hit.At < LotDetailsMaxAge)
        {
            value = (T)hit.Value!;
            return true;
        }
        value = default!;
        return false;
    }

    private T StoreDetail<T>(Guid lot, string kind, T value)
    {
        _details[(lot, kind)] = (_clock.GetUtcNow(), value);
        return value;
    }

    /// <summary>The dynamic pricing in force now; null when unknown, so nothing is said about a multiplier that was not read.</summary>
    private async Task<BackendDynamicPricing?> DynamicPricingAsync(BackendLot lot, CancellationToken ct)
    {
        if (CachedDetail<BackendDynamicPricing?>(lot.Id, "surge", out var cached)) return cached;
        try
        {
            return StoreDetail(lot.Id, "surge",
                (await GetAsync<ApiEnvelope<BackendDynamicPricing>>($"api/v1/parking-lots/{lot.Id}/dynamic-pricing", null, ct))?.Data);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fetch the dynamic pricing of {Lot}; quoting the cap only", lot.Code);
            return null;
        }
    }

    /// <summary>
    /// Free spots per floor of a lot that has its slot layout. A failure leaves the floors out instead of failing the search:
    /// the lot's own count and price are still right.
    /// </summary>
    private async Task<IReadOnlyList<FloorAvailability>> FloorsAsync(BackendLot lot, CancellationToken ct)
    {
        if (lot.Slots is not { Total: > 0 }) return [];
        if (CachedDetail<IReadOnlyList<FloorAvailability>>(lot.Id, "floors", out var cached)) return cached;
        try
        {
            var info = (await GetAsync<ApiEnvelope<BackendFacility>>($"api/v1/slots/facility-info?lotId={lot.Id}", null, ct))?.Data;
            return StoreDetail<IReadOnlyList<FloorAvailability>>(lot.Id, "floors",
                info?.Floors?.Select(f => new FloorAvailability(f.Name, f.AvailableSlots, f.TotalSlots)).ToList() ?? []);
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
        if (CachedDetail<(int, int)?>(lot.Id, "charging", out var cached)) return cached;
        try
        {
            var slots = (await GetAsync<ApiEnvelope<List<BackendSlot>>>($"api/v1/slots?lotId={lot.Id}", null, ct))?.Data ?? [];
            var charging = slots.Where(s => s.SlotType == BackendSlotType.EV).ToList();
            return StoreDetail<(int, int)?>(lot.Id, "charging", (charging.Count, charging.Count(s => s.Status == BackendSlotStatus.Available)));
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
                (LotSlotType)(int)s.SlotType, s.Status == BackendSlotStatus.Available, s.IsNearElevator, s.PositionX, s.PositionZ, s.RotationY))
            .ToList();
    }

    // Mirrors of the Backend SlotStatus / SlotType: Sprint 3 sends them as strings ("Available", "EV"), older builds as numbers.
    // The string converter reads both, so a Backend on either side of that change keeps working.
    [JsonConverter(typeof(JsonStringEnumConverter<BackendSlotStatus>))]
    private enum BackendSlotStatus { Available, Reserved, Occupied, Maintenance, Unavailable }

    [JsonConverter(typeof(JsonStringEnumConverter<BackendSlotType>))]
    private enum BackendSlotType { Standard, VIP, Handicap, EV, SubscriptionOnly }   // same order as LotSlotType

    private sealed record BackendFloorRef(Guid Id, int FloorNumber, string Name);
    private sealed record BackendSlot(string SlotCode, Guid FloorId, string ZoneName, int SlotNumber, BackendSlotStatus Status, BackendSlotType SlotType, bool IsNearElevator,
        float PositionX = 0, float PositionZ = 0, float? RotationY = null);

    // ── No Backend API yet → say so (the feature names are shown to the user) ──
    public Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct) => throw new BackendFeatureUnavailableException("quy định chung của hệ thống");
    public Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct) => throw new BackendFeatureUnavailableException("tài khoản, vé tháng và hoá đơn");

    // ── The car in a lot: the Session service's lookup by plate, for each of the user's own vehicles ──
    public async Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct)
    {
        if (token.Current is not { } bearer) return [];
        // The owner's own list: active-lookup is the lot desk's endpoint (Staff, Manager, Admin) and refuses a customer with 403 (N-28)
        var mine = (await GetAsync<ApiEnvelope<List<BackendMyActiveSession>>>("api/v1/sessions/mine/active", bearer, ct))?.Data ?? [];
        var sessions = new List<ParkingSessionInfo>();
        foreach (var s in mine)
        {
            var checkInUtc = EntryUtc(s) ?? Now.UtcDateTime.AddMinutes(-s.DurationMinutes);
            // The list carries no fee: 0 makes ToSessionInfoAsync estimate it from the check-in time
            sessions.Add(await ToSessionInfoAsync(new BackendSession(s.LotId, s.SlotCode, s.LicensePlate, 0, checkInUtc), sessions.Count + 1, ct));
        }
        return sessions;
    }

    /// <summary>
    /// Maps a backend parking session to the assistant's session view, estimating the running fee from the injected clock when the backend has not priced it yet.
    /// </summary>
    /// <param name="s">The active session returned by the backend.</param>
    /// <param name="id">The assistant-side sequential id given to this session.</param>
    /// <param name="ct">Cancellation token for the backend calls.</param>
    /// <returns>The session with lot name, floor, slot and estimated fee (0 when the fee cannot be estimated).</returns>
    private async Task<ParkingSessionInfo> ToSessionInfoAsync(BackendSession s, int id, CancellationToken ct)
    {
        await LotsAsync(ct);   // fills the lot id map
        var lotId = _ids.IdOf(s.ParkingLotId) ?? 0;
        var lot = await GetParkingLotAsync(lotId, ct);
        var checkIn = s.EntryTimeUtc is { } utc ? Vn(utc) : Now;
        var floor = "";
        try
        {
            floor = (await GetLotSlotsAsync(lotId, ct)).FirstOrDefault(slot => slot.Code == s.SlotCode)?.FloorName ?? "";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not fetch the slots of lot {LotId}; the car's floor is left out", lotId);
        }

        var fee = s.TotalFeeVnd;
        if (fee <= 0)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((Now - checkIn).TotalMinutes));
            var quote = await EstimateFeeAsync(lotId, checkIn, minutes, isGuest: false, ct);
            fee = quote.Success ? (long)quote.Value!.Amount : 0;
        }
        return new ParkingSessionInfo(id, s.EntryLicensePlate, lotId, lot?.Name ?? "Bãi đỗ", floor, s.SlotCode, checkIn, fee);
    }

    private sealed record BackendSession(Guid ParkingLotId, string SlotCode, string EntryLicensePlate, long TotalFeeVnd, DateTime? EntryTimeUtc);

    private sealed record BackendMyActiveSession(string LicensePlate, Guid LotId, string SlotCode, string? EntryDate, string? EntryTime, int DurationMinutes);

    /// <summary>"11-11-2026" + "08:00:00" are Vietnam time; null when the Backend sends another format.</summary>
    private static DateTime? EntryUtc(BackendMyActiveSession s) =>
        DateTime.TryParseExact($"{s.EntryDate} {s.EntryTime}", "dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? new DateTimeOffset(local, VietnamTime.Offset).UtcDateTime
            : null;

    // ── Money and notifications of the signed-in user (read only) ──
    public async Task<decimal> GetWalletBalanceAsync(string userId, CancellationToken ct) =>
        (await GetAsync<ApiEnvelope<BackendWallet>>("api/v1/wallet", RequireToken(), ct))?.Data?.Balance
        ?? throw new InvalidOperationException("wallet returned no data");

    public async Task<IReadOnlyList<PaymentRecord>> GetRecentPaymentsAsync(string userId, int count, CancellationToken ct) =>
        ((await GetAsync<ApiEnvelope<BackendPage<BackendPayment>>>($"api/v1/payments/history?page=1&pageSize={count}", RequireToken(), ct))?.Data?.Items ?? [])
        .Take(count)
        .Select(p => new PaymentRecord(Vn(p.PayDate ?? p.CreatedAt), p.Amount, PaymentStatus(p.Status)))
        .ToList();

    public async Task<int> GetUnreadNotificationCountAsync(string userId, CancellationToken ct) =>
        (await GetAsync<ApiEnvelope<BackendUnreadCount>>("api/v1/notifications/unread-count", RequireToken(), ct))?.Data?.Count
        ?? throw new InvalidOperationException("unread-count returned no data");

    public async Task<JsonElement?> GetMineAsync(string path, CancellationToken ct) =>
        (await GetAsync<JsonElement>(path, RequireToken(), ct)) is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("data", out var data)
            ? data : null;

    public async Task<BackendResult<JsonElement>> PostMineAsync(string path, object? body, CancellationToken ct)
    {
        var result = await SendForResultAsync<System.Text.Json.Nodes.JsonNode>(path, HttpMethod.Post, body ?? new { }, ct);
        return result.Success
            ? BackendResult<JsonElement>.Ok(JsonSerializer.SerializeToElement(result.Value))
            : BackendResult<JsonElement>.Fail(result.ErrorCode!, result.ErrorMessage!);
    }

    // A user id without a JWT (demo user) has no Backend account to read: the reply asks to sign in, it is not a session expiry
    private string RequireToken() => token.Current ?? throw new UnauthorizedAccessException("No user token to read personal data with");

    private static string PaymentStatus(string? status) => status switch
    {
        "Completed" or "Success" => "thành công",
        "Pending" or "Processing" => "đang xử lý",
        "Failed" => "thất bại",
        "Cancelled" or "Canceled" => "đã huỷ",
        "Expired" => "hết hạn",
        _ => "không rõ"
    };

    private sealed record BackendWallet(decimal Balance);
    private sealed record BackendPayment(decimal Amount, string? Status, DateTime? PayDate, DateTime CreatedAt);
    private sealed record BackendUnreadCount(int Count);
    // ── Reservations: the Parking service's reservation API (US-4.1 pending hold, task 23 slot availability) ──
    private const int MinBookingMinutes = 30, MaxBookingMinutes = 7 * 24 * 60;   // mirrors the Backend validator (7 days, Owner 23/11)
    private readonly ConcurrentDictionary<Guid, int> _reservationIds = new();
    private readonly ConcurrentDictionary<int, Guid> _reservationGuids = new();
    private int _nextReservationId;

    public async Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct)
    {
        if (token.Current is not { } bearer) return [];
        var body = await GetAsync<ApiEnvelope<BackendReservation>>("api/v1/reservations/active", bearer, ct);
        return body?.Data is { } r ? [await ToReservationInfoAsync(r, ct)] : [];
    }

    public async Task<IReadOnlyList<ReservationInfo>> GetRecentReservationsAsync(string userId, int count, CancellationToken ct)
    {
        if (count <= 0 || token.Current is not { } bearer) return [];
        var pageSize = Math.Min(count, 50);
        var body = await GetAsync<ApiEnvelope<BackendPage<BackendReservation>>>($"api/v1/reservations/mine?page=1&pageSize={pageSize}", bearer, ct);
        if (body?.Data?.Items is not { Count: > 0 } items) return [];

        var reservations = new List<ReservationInfo>();
        foreach (var item in items.Take(pageSize))
            reservations.Add(await ToReservationInfoAsync(item, ct));
        return reservations;
    }

    public async Task<ReservationInfo?> FindReservationByCodeAsync(string userId, string code, CancellationToken ct)
    {
        if (token.Current is not { } bearer || string.IsNullOrWhiteSpace(code)) return null;
        var search = Uri.EscapeDataString(code.ToUpperInvariant());
        for (var page = 1; ; page++)
        {
            var body = await GetAsync<ApiEnvelope<BackendPage<BackendReservation>>>(
                $"api/v1/reservations/mine?page={page}&pageSize=50&search={search}", bearer, ct);
            if (body?.Data is not { Items.Count: > 0 } results) return null;

            // The history endpoint also searches slot, lot and plate text, so a result only counts when its code matches.
            var match = results.Items.FirstOrDefault(r => string.Equals(r.ReservationCode, code, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return await ToReservationInfoAsync(match, ct);
            if (page >= results.TotalPages) return null;
        }
    }

    /// <summary>
    /// Checks a reservation request against the booking rules (duration limits, start time against the injected clock, sign-in) before a draft is shown to the user.
    /// </summary>
    /// <param name="userId">The signed-in user asking for the reservation.</param>
    /// <param name="request">The lot, plate, start time and duration requested.</param>
    /// <param name="ct">Cancellation token for the backend calls.</param>
    /// <returns>The reservation draft on success, or a failure with an error code and a Vietnamese message.</returns>
    public async Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct)
    {
        if (request.DurationMinutes < MinBookingMinutes)
            return BackendResult<ReservationDraft>.Fail("DURATION_TOO_SHORT", "Thời lượng đặt chỗ tối thiểu là 30 phút.");
        if (request.DurationMinutes > MaxBookingMinutes)
            return BackendResult<ReservationDraft>.Fail("DURATION_TOO_LONG", "Thời lượng đặt chỗ tối đa là 7 ngày.");
        if (request.StartTime < _clock.GetUtcNow().AddMinutes(-10))   // the Backend's own tolerance
            return BackendResult<ReservationDraft>.Fail("START_IN_PAST", "Thời gian bắt đầu đã qua.");
        if (token.Current is not { } bearer)
            return BackendResult<ReservationDraft>.Fail("LOGIN_REQUIRED", "Bạn cần đăng nhập để đặt chỗ.");

        var lots = (await LotsAsync(ct)).Lots;
        if (lots.FirstOrDefault(l => l.Id == request.LotId) is not { } lot || _ids.GuidOf(lot.Id) is not { } lotGuid)
            return BackendResult<ReservationDraft>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{request.LotId}.");

        var vehicles = await GetUserVehiclesAsync(userId, ct);
        var vehicle = vehicles.FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, request.PlateNumber));
        if (vehicle is null)
            // Never echo an unowned plate; listing the user's own registered plates is safe.
            return BackendResult<ReservationDraft>.Fail("VEHICLE_NOT_OWNED", vehicles.Count == 0
                ? "Bạn chưa đăng ký xe nào nên mình chưa đặt chỗ được. Bạn thêm xe ở mục \"Xe của tôi\" trước nhé."
                : $"Biển số bạn nhập chưa có trong danh sách xe của bạn (xe đã đăng ký: " +
                  $"{string.Join(", ", vehicles.Select(v => v.PlateNumber))}). Bạn trả lời bằng một biển số trong số đó, hoặc thêm xe ở mục \"Xe của tôi\".");
        if (!lot.VehicleTypes.Contains(vehicle.VehicleType))
            return BackendResult<ReservationDraft>.Fail("VEHICLE_TYPE_NOT_ACCEPTED",
                $"{lot.Name} chỉ nhận {string.Join(", ", lot.VehicleTypes.Select(VehicleCategories.Label))}, " +
                $"chưa nhận {VehicleCategories.Label(vehicle.VehicleType)} như xe {vehicle.PlateNumber} của bạn.");

        var end = request.StartTime.AddMinutes(request.DurationMinutes);
        // Booking returns a bare array since BE df43cca (16/11); older builds wrapped it in {data:[…]}.
        var free = await GetAsync<JsonElement>(
            $"api/v1/reservations/availability?lotId={lotGuid}&startTime={Utc(request.StartTime)}&endTime={Utc(end)}", bearer, ct);
        var slots = free.ValueKind == JsonValueKind.Object && free.TryGetProperty("data", out var data) ? data : free;
        if (slots.ValueKind != JsonValueKind.Array)   // an unknown shape is a contract break, not a full lot
            throw new InvalidOperationException($"Unexpected availability response: {free.ValueKind}");
        if (slots.GetArrayLength() == 0)
            return BackendResult<ReservationDraft>.Fail("LOT_FULL", $"{lot.Name} không còn ô trống trong khung giờ này.");

        if (!(await LotsAsync(ct)).Pricing.TryGetValue(lot.Id, out var tariff))
            return BackendResult<ReservationDraft>.Fail("NO_TARIFF", $"{lot.Name} chưa có bảng giá trên hệ thống.");
        if (await ReservationQuoteAsync(lot, lotGuid, tariff, request, end, bearer, ct) is not { } fee)
            return BackendResult<ReservationDraft>.Fail(PriceUnavailable, PriceUnavailableMessage);
        return BackendResult<ReservationDraft>.Ok(new ReservationDraft(lot, vehicle.PlateNumber, request.StartTime, end, fee) { Vehicle = vehicle });
    }

    /// <summary>
    /// Booking's own quote, peak-hour surcharge included, so the draft shows what the user will be charged. If that API fails,
    /// Navi's tariff calculation, which says the surcharge is not in it rather than showing a short total as exact.
    /// </summary>
    private async Task<FeeQuote?> ReservationQuoteAsync(ParkingLotInfo lot, Guid lotGuid, BackendPricing tariff, ReservationRequest request,
        DateTimeOffset end, string? bearer, CancellationToken ct)
    {
        try
        {
            var quote = (await GetAsync<ApiEnvelope<BackendReservationQuote>>(
                $"api/v1/reservations/quote?lotId={lotGuid}&startTime={Utc(request.StartTime)}&endTime={Utc(end)}", bearer, ct))?.Data
                ?? throw new InvalidOperationException("reservations/quote returned no data");
            return LotTariff.FromReservationQuote(lot, quote, tariff, request.DurationMinutes);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Reservation quote of {Lot} failed", lot.Code);
            return null;
        }
    }

    internal const string PriceUnavailable = "PRICE_UNAVAILABLE";
    internal const string PriceUnavailableMessage = "Mình chưa lấy được giá từ hệ thống lúc này nên chưa báo số tiền được. Bạn thử lại sau ít phút nhé.";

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
            // Booking's codes (ReservationDtos: car4, car7, moto, ev). shortcut: van/truck go as car4 until Booking has codes for them.
            VehicleType = d.Vehicle switch
            {
                { IsElectric: true } => "ev",
                { VehicleType: VehicleCategories.Motorbike } => "moto",
                _ => "car4"
            },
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
        // Confirmed/active bookings must be viewed and cancelled on the Booking History page rather than in-chat draft cancellation
        if (info.Status is ReservationStatus.Confirmed or ReservationStatus.CheckedIn)
        {
            var code = Application.Tools.Account.GetMyReservationsTool.IsPublicBookingCode(info.Code) ? info.Code! : $"#{info.Id}";
            return BackendResult<CancellationQuote>.Fail("RESERVATION_NOT_CANCELLABLE",
                $"Đơn đặt chỗ {code} đã được đặt. Bạn xem chi tiết và huỷ tại trang Lịch sử đặt chỗ nhé.");
        }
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
            status == ReservationStatus.PendingPayment ? Vn(r.HoldExpiresAt) : null, status, isPaid, r.TotalAmount) { Code = r.ReservationCode };
    }

    // The Parking service stores and returns UTC without an offset
    private static DateTimeOffset Vn(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(VietnamTime.Offset);
    private static string Utc(DateTimeOffset t) => Uri.EscapeDataString(t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));

    private sealed record ApiResult<T>(T? Data, string? ErrorCode, string? Message);
    private sealed record BackendReservation(
        Guid Id, string ReservationCode, Guid ParkingLotId, Guid SlotId, string SlotCode, string PlateNumber, string VehicleType,
        DateTime StartTime, DateTime EndTime, DateTime HoldExpiresAt, int RemainingHoldSeconds, string Status, long TotalAmount);
}
