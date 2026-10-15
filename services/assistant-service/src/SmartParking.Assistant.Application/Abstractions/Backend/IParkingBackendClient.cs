namespace SmartParking.Assistant.Application.Abstractions.Backend;

/// <summary>
/// Contract between the Assistant Service and the central Backend.
/// Per SRS 2.2 / 6.1: the Backend is the ONLY place that makes business decisions (fees, spot checks,
/// vehicle ownership, creating/cancelling reservations). The assistant only reads data and forwards user-confirmed requests.
///
/// Today: <see cref="Mock.MockParkingBackendClient"/>. Once the Backend publishes its .proto, add a GrpcParkingBackendClient
/// implementing this interface and switch the DI registration — no tool/orchestrator changes.
/// Every method taking a userId must be authorised by the Backend (userId comes from the JWT, never from the model).
/// </summary>
public interface IParkingBackendClient
{
    // ── Parking lots (no sign-in needed) ─────────────────────────
    Task<IReadOnlyList<NearbyLot>> SearchNearbyLotsAsync(GeoPoint origin, double radiusKm, CancellationToken ct);
    Task<IReadOnlyList<ParkingLotInfo>> GetParkingLotsAsync(CancellationToken ct);
    Task<ParkingLotInfo?> GetParkingLotAsync(int lotId, CancellationToken ct);
    Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct);
    Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct);

    // ── Personal data (userId from the JWT required) ────────────
    Task<IReadOnlyList<VehicleInfo>> GetUserVehiclesAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct);
    /// <summary>[B3/B4/B7] Monthly passes, outstanding debt, receipts – the real Backend joins Booking + Payment.</summary>
    Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct);

    // ── Reserve / cancel: Validate/Preview change nothing; Create/Cancel only after the user confirms ──
    Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct);
    Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct);
    Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct);
    Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct);
}
