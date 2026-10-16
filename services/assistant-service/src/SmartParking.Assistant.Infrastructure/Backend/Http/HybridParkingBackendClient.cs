using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.Infrastructure.Backend.Http;

/// <summary>
/// Real Backend (through the API Gateway) for what it already serves, the mock for everything it doesn't have yet.
/// Real today: the signed-in user's vehicles (Vehicle service, GET /api/user/vehicle/my-vehicles).
/// Still mock: lots, fees, policies, sessions, reservations, account – no Backend API yet; the parking lot API has no
/// coordinates / prices / opening hours, so lots stay mock until it does.
/// A Backend failure is thrown, never hidden behind mock data: ToolRegistry turns it into BACKEND_ERROR and the
/// assistant tells the user to try again.
/// </summary>
public sealed class HybridParkingBackendClient(MockParkingBackendClient mock, IHttpClientFactory http, IUserAccessToken token)
    : IParkingBackendClient
{
    public const string HttpClientName = "backend";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<VehicleInfo>> GetUserVehiclesAsync(string userId, CancellationToken ct)
    {
        // No JWT = demo user from the dev header: they only exist in the mock data.
        if (token.Current is not { } bearer) return await mock.GetUserVehiclesAsync(userId, ct);

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/user/vehicle/my-vehicles");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);   // the Backend reads the user from it
        using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var vehicles = await response.Content.ReadFromJsonAsync<List<BackendVehicle>>(Json, ct) ?? [];
        return vehicles.Where(v => v.IsActive).Select(v => new VehicleInfo(
            v.LicensePlate,
            VehicleCategories.Car,   // shortcut: the Vehicle API has no vehicle type yet (it registers cars); map it once it does
            v.VehicleBrand ?? "",
            v.VehicleModel ?? "",
            v.VehicleColor ?? "",
            v.EngineType is "ev" or "electric")).ToList();
    }

    private sealed record BackendVehicle(
        string LicensePlate, string? EngineType, string? VehicleBrand, string? VehicleModel, string? VehicleColor, bool IsActive = true);

    // ── Not in the Backend yet → mock ──
    public Task<IReadOnlyList<NearbyLot>> SearchNearbyLotsAsync(GeoPoint origin, double radiusKm, CancellationToken ct) =>
        mock.SearchNearbyLotsAsync(origin, radiusKm, ct);
    public Task<IReadOnlyList<ParkingLotInfo>> GetParkingLotsAsync(CancellationToken ct) => mock.GetParkingLotsAsync(ct);
    public Task<ParkingLotInfo?> GetParkingLotAsync(int lotId, CancellationToken ct) => mock.GetParkingLotAsync(lotId, ct);
    public Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct) => mock.GetPoliciesAsync(ct);
    public Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct) =>
        mock.EstimateFeeAsync(lotId, start, durationMinutes, isGuest, ct);
    public Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct) => mock.GetActiveSessionsAsync(userId, ct);
    public Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct) => mock.GetUserReservationsAsync(userId, ct);
    public Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct) => mock.GetAccountAsync(userId, ct);
    public Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct) =>
        mock.ValidateReservationAsync(userId, request, ct);
    public Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct) =>
        mock.CreateReservationAsync(userId, request, ct);
    public Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct) =>
        mock.PreviewCancellationAsync(userId, reservationId, ct);
    public Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct) =>
        mock.CancelReservationAsync(userId, reservationId, ct);
}
