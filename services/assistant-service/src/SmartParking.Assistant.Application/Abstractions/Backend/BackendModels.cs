namespace SmartParking.Assistant.Application.Abstractions.Backend;

public sealed record ParkingLotInfo(
    int Id,
    string Code,
    string Name,
    string Address,
    double Latitude,
    double Longitude,
    int TotalCapacity,
    int AvailableSpots,
    decimal HourlyRate,
    decimal OvernightRate,
    string OperatingHours,
    bool IsOpenNow,
    bool HasEvCharging,
    bool HasCoveredRoof,
    bool HasElevator)
{
    public bool IsFull => AvailableSpots <= 0;

    /// <summary>Các loại xe bãi nhận – giá trị trong <see cref="VehicleCategories"/>.</summary>
    public IReadOnlyList<string> VehicleTypes { get; init; } = [VehicleCategories.Car];

    /// <summary>Khu vực (vd "TP.HCM – Thủ Đức") để tìm theo vùng.</summary>
    public string? Area { get; init; }

    public bool AcceptsCars => VehicleTypes.Contains(VehicleCategories.Car);
    public string? Phone { get; init; }
    public double? Rating { get; init; }
    public int ReviewCount { get; init; }

    /// <summary>Có thể gợi ý/đặt cho ô tô ngay lúc này.</summary>
    public bool IsBookableForCars => AcceptsCars && !IsFull && IsOpenNow;
}

public sealed record NearbyLot(ParkingLotInfo Lot, double DistanceKm);

public sealed record VehicleInfo(string PlateNumber, string VehicleType, string Brand, string Model, string Color, bool IsElectric);

public sealed record ParkingSessionInfo(
    int Id,
    string PlateNumber,
    int LotId,
    string LotName,
    string Floor,
    string SlotCode,
    DateTimeOffset CheckInTime,
    decimal EstimatedFee);

public sealed record ReservationInfo(
    int Id,
    string PlateNumber,
    int LotId,
    string LotName,
    string SlotCode,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    DateTimeOffset? HoldExpiresAt,
    string Status,
    bool IsPaid,
    decimal EstimatedFee);

public sealed record ReservationRequest(int LotId, string PlateNumber, DateTimeOffset StartTime, int DurationMinutes);

public sealed record ReservationDraft(ParkingLotInfo Lot, string PlateNumber, DateTimeOffset StartTime, DateTimeOffset EndTime, FeeQuote Fee);

public sealed record FeeQuote(int LotId, string LotName, int DurationMinutes, decimal Amount, IReadOnlyList<string> Breakdown);

public sealed record CancellationQuote(ReservationInfo Reservation, int RefundPercent, decimal RefundAmount, string Note);

public sealed record PolicyInfo(string Topic, string Title, string Content);

public sealed record BackendResult<T>(bool Success, T? Value, string? ErrorCode, string? ErrorMessage)
{
    public static BackendResult<T> Ok(T value) => new(true, value, null, null);
    public static BackendResult<T> Fail(string errorCode, string errorMessage) => new(false, default, errorCode, errorMessage);
}
