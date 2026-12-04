namespace SmartParking.Assistant.Application.Abstractions.Backend;

/// <summary>
/// Contract between the Assistant Service and the central Backend.
/// Per SRS 2.2 / 6.1: the Backend is the ONLY place that makes business decisions (fees, spot checks,
/// vehicle ownership, creating/cancelling reservations). The assistant only reads data and forwards user-confirmed requests.
///
/// Implementations (picked by Backend:Mode in Infrastructure/DependencyInjection.cs – no tool/orchestrator changes):
/// HybridParkingBackendClient (default: real Backend data only, through the API Gateway; no API yet → BackendFeatureUnavailableException) and
/// MockParkingBackendClient (simulated data only: unit tests and the Demo page).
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
    /// <summary>Every slot of the lot with its live status; empty when the lot has no slot layout yet (or is unknown).</summary>
    Task<IReadOnlyList<LotSlot>> GetLotSlotsAsync(int lotId, CancellationToken ct);

    /// <summary>
    /// The signed-in user's own data at a fixed Gateway path (plan 27/11 GĐ 8: history, passes, loyalty, notifications) as the
    /// envelope's <c>data</c>. Paths are constants in the tools, never from the model. Default (mock): null = not available.
    /// </summary>
    Task<System.Text.Json.JsonElement?> GetMineAsync(string path, CancellationToken ct) => Task.FromResult<System.Text.Json.JsonElement?>(null);

    /// <summary>A confirmed draft's write at a fixed Gateway path, with the user's token. Default (mock): not available.</summary>
    Task<BackendResult<System.Text.Json.JsonElement>> PostMineAsync(string path, object? body, CancellationToken ct) =>
        Task.FromResult(BackendResult<System.Text.Json.JsonElement>.Fail("NOT_AVAILABLE", "Chế độ demo chưa hỗ trợ thao tác này."));

    /// <summary>Registers a monthly pass (pending payment). Default: not offered (mock data has no subscriptions).</summary>
    Task<BackendResult<MonthlyPassInfo>> CreateMonthlyPassAsync(string userId, MonthlyPassRequest request, CancellationToken ct) =>
        Task.FromResult(BackendResult<MonthlyPassInfo>.Fail("NOT_AVAILABLE", "Chế độ demo chưa hỗ trợ đăng ký vé tháng."));

    /// <summary>
    /// Price of a monthly pass. Default: the lot's listed monthly plans (mock data); the HTTP client asks Booking's quote API.
    /// </summary>
    /// <param name="planType">"Fixed" or "Random".</param>
    async Task<BackendResult<MonthlyPassQuote>> GetMonthlyPassQuoteAsync(int lotId, string planType, DateOnly start, int months, CancellationToken ct)
    {
        if (await GetParkingLotAsync(lotId, ct) is not { } lot)
            return BackendResult<MonthlyPassQuote>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{lotId}.");
        var wanted = planType.Equals("Fixed", StringComparison.OrdinalIgnoreCase) ? "reserved_24_7" : "random";
        if (lot.MonthlyPlans.FirstOrDefault(p => p.Type == wanted) is not { } plan)
            return BackendResult<MonthlyPassQuote>.Fail("NO_MONTHLY_PLAN", $"{lot.Name} chưa bán gói vé tháng này.");
        var fee = (long)plan.PricePerMonth;
        return BackendResult<MonthlyPassQuote>.Ok(new MonthlyPassQuote(lot.Id, lot.Name, planType, start, start.AddMonths(months), months, fee, fee * months));
    }

    // ── Personal data (userId from the JWT required) ────────────
    /// <summary>Identity profile (name, phone) – null when the Backend has none for this user (e.g. demo users).</summary>
    Task<UserProfile?> GetProfileAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<VehicleInfo>> GetUserVehiclesAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ReservationInfo>> GetRecentReservationsAsync(string userId, int count, CancellationToken ct);
    Task<ReservationInfo?> FindReservationByCodeAsync(string userId, string code, CancellationToken ct);
    /// <summary>[B3/B4/B7] Monthly passes, outstanding debt, receipts – the real Backend joins Booking + Payment.</summary>
    Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct);
    /// <summary>Read-only money data, answered from fixed templates and never given to the model.</summary>
    Task<decimal> GetWalletBalanceAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<PaymentRecord>> GetRecentPaymentsAsync(string userId, int count, CancellationToken ct);
    Task<int> GetUnreadNotificationCountAsync(string userId, CancellationToken ct);

    // ── Reserve / cancel: Validate/Preview change nothing; Create/Cancel only after the user confirms ──
    Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct);
    Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct);
    Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct);
    Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct);
}
