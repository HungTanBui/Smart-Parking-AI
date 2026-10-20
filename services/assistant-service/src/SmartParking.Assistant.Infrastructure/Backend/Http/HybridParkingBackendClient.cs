using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.Infrastructure.Backend.Http;

/// <summary>
/// Real data only: what the Backend (through the API Gateway) serves, nothing made up.
/// Real today: the signed-in user's profile (Identity, GET /api/user/profile) and vehicles (Vehicle service, GET /api/vehicles, or the older
/// GET /api/user/vehicle/my-vehicles),
/// and "Bãi xe Nguyễn Huệ", the one lot the Backend has: live spot counts from the Parking service (GET /api/v1/slots/facility-info),
/// prices / hours / rules copied from its FE page (NguyenHueLot, kept in the mock store so it can carry the live counts).
/// No Backend API yet (other lots, general policies, sessions, reservations, account) → BackendFeatureUnavailableException:
/// ToolRegistry turns it into NOT_AVAILABLE and the assistant says the feature is not ready. Add the API call here when the Backend has it.
/// A Backend failure is thrown too: ToolRegistry turns it into BACKEND_ERROR and the assistant tells the user to try again.
/// </summary>
public sealed class HybridParkingBackendClient(
    MockParkingBackendClient mock, IHttpClientFactory http, IUserAccessToken token, ILogger<HybridParkingBackendClient> logger)
    : IParkingBackendClient
{
    private static readonly TimeSpan SpotsMaxAge = TimeSpan.FromSeconds(15);
    private DateTimeOffset _spotsFetchedAt = DateTimeOffset.MinValue;
    public const string HttpClientName = "backend";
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

    private async Task<HttpResponseMessage> SendAsync(string path, string bearer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);   // the Backend reads the user from it
        return await http.CreateClient(HttpClientName).SendAsync(request, ct);
    }

    private async Task<T?> GetAsync<T>(string path, string bearer, CancellationToken ct)
    {
        using var response = await SendAsync(path, bearer, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    private sealed record BackendVehicle(
        string LicensePlate, string? EngineType, string? VehicleBrand, string? VehicleModel, string? VehicleColor, bool IsActive = true,
        string? VehicleType = null);

    // ── Lots: only the Backend's own lot (the mock store holds it with its live spot counts) ──
    public async Task<IReadOnlyList<NearbyLot>> SearchNearbyLotsAsync(GeoPoint origin, double radiusKm, CancellationToken ct)
    {
        await RefreshBackendLotAsync(ct);
        return (await mock.SearchNearbyLotsAsync(origin, radiusKm, ct)).Where(n => n.Lot.Id == NguyenHueLot.Id).ToList();
    }

    public async Task<IReadOnlyList<ParkingLotInfo>> GetParkingLotsAsync(CancellationToken ct)
    {
        await RefreshBackendLotAsync(ct);
        return (await mock.GetParkingLotsAsync(ct)).Where(l => l.Id == NguyenHueLot.Id).ToList();
    }

    public async Task<ParkingLotInfo?> GetParkingLotAsync(int lotId, CancellationToken ct)
    {
        if (lotId != NguyenHueLot.Id) return null;
        await RefreshBackendLotAsync(ct);
        return await mock.GetParkingLotAsync(lotId, ct);
    }

    public async Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct)
    {
        if (lotId != NguyenHueLot.Id) return BackendResult<FeeQuote>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{lotId}.");
        await RefreshBackendLotAsync(ct);   // its "under 15% free" surcharge needs the live count
        return await mock.EstimateFeeAsync(lotId, start, durationMinutes, isGuest, ct);
    }

    /// <summary>
    /// A failure hides the count ("chưa lấy được số chỗ") instead of failing the search: one lot's live count must not
    /// break answers about the hundreds of others, and its price/rules are still right.
    /// </summary>
    private async Task RefreshBackendLotAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _spotsFetchedAt < SpotsMaxAge) return;
        try
        {
            using var response = await http.CreateClient(HttpClientName).GetAsync("api/v1/slots/facility-info", ct);
            response.EnsureSuccessStatusCode();
            var info = (await response.Content.ReadFromJsonAsync<ApiEnvelope<BackendFacility>>(Json, ct))?.Data
                       ?? throw new InvalidOperationException("facility-info returned no data");
            mock.ApplyLiveSpots(NguyenHueLot.Id, info.AvailableSlots,
                info.Floors?.Select(f => new FloorAvailability(f.Name, f.AvailableSlots, f.TotalSlots)).ToList());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fetch the spot counts of {Lot} from the Backend; showing it without them", NguyenHueLot.Code);
            mock.ApplyLiveSpots(NguyenHueLot.Id, null, null);
        }
        _spotsFetchedAt = DateTimeOffset.UtcNow;
    }

    private sealed record BackendFacility(int AvailableSlots, List<BackendFloor>? Floors);
    private sealed record BackendFloor(string Name, int TotalSlots, int AvailableSlots);

    // ── No Backend API yet → say so (the feature names are shown to the user) ──
    public Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct) => throw new BackendFeatureUnavailableException("quy định chung của hệ thống");
    public Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct) => throw new BackendFeatureUnavailableException("tìm xe đang gửi");
    public Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct) => throw new BackendFeatureUnavailableException("xem chỗ đã đặt");
    public Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct) => throw new BackendFeatureUnavailableException("tài khoản, vé tháng và hoá đơn");
    public Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct) =>
        throw new BackendFeatureUnavailableException("đặt chỗ trước");
    public Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct) =>
        throw new BackendFeatureUnavailableException("đặt chỗ trước");
    public Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct) =>
        throw new BackendFeatureUnavailableException("huỷ chỗ đã đặt");
    public Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct) =>
        throw new BackendFeatureUnavailableException("huỷ chỗ đã đặt");
}
