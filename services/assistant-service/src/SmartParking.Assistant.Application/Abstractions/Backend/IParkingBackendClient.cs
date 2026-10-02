namespace SmartParking.Assistant.Application.Abstractions.Backend;

/// <summary>
/// Hợp đồng giữa Assistant Service và Backend trung tâm.
/// Theo SRS 2.2 / 6.1: Backend là nơi DUY NHẤT ra quyết định nghiệp vụ (tính phí, kiểm tra chỗ,
/// quyền sở hữu xe, tạo/huỷ đặt chỗ). Assistant chỉ đọc dữ liệu và chuyển yêu cầu đã được người dùng xác nhận.
///
/// Hiện tại: <see cref="Mock.MockParkingBackendClient"/>. Khi Backend có .proto, thêm GrpcParkingBackendClient
/// implement interface này và đổi đăng ký DI — không phải sửa tool/orchestrator.
/// Mọi method nhận userId đều phải được Backend kiểm tra quyền (userId lấy từ JWT, không lấy từ model).
/// </summary>
public interface IParkingBackendClient
{
    // ── Bãi đỗ (không cần đăng nhập) ─────────────────────────────
    Task<IReadOnlyList<NearbyLot>> SearchNearbyLotsAsync(GeoPoint origin, double radiusKm, CancellationToken ct);
    Task<IReadOnlyList<ParkingLotInfo>> GetParkingLotsAsync(CancellationToken ct);
    Task<ParkingLotInfo?> GetParkingLotAsync(int lotId, CancellationToken ct);
    Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct);
    Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct);

    // ── Dữ liệu cá nhân (bắt buộc userId từ JWT) ────────────────
    Task<IReadOnlyList<VehicleInfo>> GetUserVehiclesAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct);

    // ── Đặt / huỷ chỗ: Validate/Preview không thay đổi dữ liệu; Create/Cancel chỉ gọi sau khi user xác nhận ──
    Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct);
    Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct);
    Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct);
    Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct);
}
