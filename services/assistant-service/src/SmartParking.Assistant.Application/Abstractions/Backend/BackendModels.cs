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
    /// <summary>The live count could not be fetched: AvailableSpots is stale and must not be shown.</summary>
    public bool SpotsUnknown { get; init; }
    public bool IsFull => !SpotsUnknown && AvailableSpots <= 0;

    public decimal? HeightLimitMeters { get; init; }
    public bool OperatingHoursKnown { get; init; } = true;

    /// <summary>Tariffs that don't fit "rate per hour" (e.g. "30.000đ / 90 phút đầu, sau đó 10.000đ/giờ"); null = HourlyRate/OvernightRate say it all.</summary>
    public string? PriceNote { get; init; }
    public string? OvernightNote { get; init; }
    /// <summary>Lot-specific house rules and hotline.</summary>
    public string? Rules { get; init; }

    /// <summary>Vehicle types the lot accepts – values from <see cref="VehicleCategories"/>.</summary>
    public IReadOnlyList<string> VehicleTypes { get; init; } = [VehicleCategories.Car];

    /// <summary>Area (e.g. "TP.HCM – Thủ Đức") for area search.</summary>
    public string? Area { get; init; }

    public bool AcceptsCars => VehicleTypes.Contains(VehicleCategories.Car);
    public string? Phone { get; init; }
    public double? Rating { get; init; }
    public int ReviewCount { get; init; }

    /// <summary>Can be suggested/reserved for a car right now.</summary>
    public bool IsBookableForCars => AcceptsCars && !IsFull && IsOpenNow;

    /// <summary>[B2] Free spots per floor/zone – counts only Free spots (not Maintenance/Reserved).</summary>
    public IReadOnlyList<FloorAvailability> Floors { get; init; } = [];

    /// <summary>Free EV charging slots from the slot layout; null when the lot has none or the layout is unknown.</summary>
    public int? FreeChargingSlots { get; init; }

    /// <summary>[B3] Monthly passes the lot sells (capped at 30% of all spots – US-4.5).</summary>
    public IReadOnlyList<MonthlyPlan> MonthlyPlans { get; init; } = [];
}

public sealed record UserProfile(string FullName, string? PhoneNumber, string MaskedEmail);

public sealed record AccountSummary(
    IReadOnlyList<SubscriptionInfo> Subscriptions,
    IReadOnlyList<OutstandingPaymentInfo> OutstandingPayments,
    bool BookingLocked,
    IReadOnlyList<ReceiptInfo> Receipts);

/// <summary>Type as in <see cref="MonthlyPlan"/>: "random" | "reserved_24_7". SlotCode only for fixed spots.</summary>
public sealed record SubscriptionInfo(string LotName, string Type, string PlateNumber, DateTimeOffset ValidFrom, DateTimeOffset ValidUntil, string? SlotCode);

public sealed record OutstandingPaymentInfo(decimal Amount, string Reason, DateTimeOffset CreatedAt);

public sealed record ReceiptInfo(string LotName, decimal Amount, string PaymentMethod, DateTimeOffset PaidAt, string Description);

public sealed record FloorAvailability(string Floor, int AvailableSpots, int TotalSpots);

/// <summary>
/// One slot of a lot as the Parking service reports it; <see cref="IsFree"/> = status Available. X/Z: position on the lot map (map units);
/// RotationY: the slot box's turn in radians, which says the lane it opens onto (null = unknown).
/// </summary>
public sealed record LotSlot(string Code, int FloorNumber, string FloorName, string ZoneName, int Number, LotSlotType Type, bool IsFree, bool IsNearElevator,
    float X = 0, float Z = 0, float? RotationY = null);

/// <summary>Same order as the Backend's SlotType (Standard, VIP, Handicap, EV, SubscriptionOnly).</summary>
public enum LotSlotType { Standard, Vip, Accessible, EvCharging, MonthlyPass }

/// <summary>Type: "random" (any free spot) | "reserved_24_7" (fixed spot 24/7).</summary>
public sealed record MonthlyPlan(string Type, decimal PricePerMonth, int Remaining);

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
    decimal EstimatedFee,
    SpotObservation? Camera = null);

/// <summary>
/// Last time a parking-area camera (vision-service, spots/analyze) saw this car – the Backend stores it and returns it with the session.
/// Status is vision's SpotStatus: Ok | Unexpected | WrongVehicle | WrongType | Unverified.
/// </summary>
public sealed record SpotObservation(string SlotCode, string Status, DateTimeOffset ObservedAt);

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
    decimal EstimatedFee)
{
    /// <summary>The Backend's booking code (e.g. RES-20261104-000001), the one the user sees on the booking page; null when unknown.</summary>
    public string? Code { get; init; }
}

public sealed record ReservationRequest(int LotId, string PlateNumber, DateTimeOffset StartTime, int DurationMinutes);

public sealed record ReservationDraft(ParkingLotInfo Lot, string PlateNumber, DateTimeOffset StartTime, DateTimeOffset EndTime, FeeQuote Fee)
{
    /// <summary>The user's vehicle with that plate, when the Backend returned it (its type picks the reservation's vehicle type).</summary>
    public VehicleInfo? Vehicle { get; init; }
}

/// <summary>A monthly pass price (Booking subscriptions/quote): <see cref="TotalAmount"/> = <see cref="MonthlyFee"/> × <see cref="Months"/>.</summary>
/// <param name="PlanType">"Fixed" (own slot) or "Random" (any free slot, with a monthly quota).</param>
public sealed record MonthlyPassQuote(int LotId, string LotName, string PlanType, DateOnly StartDate, DateOnly EndDate, int Months,
    long MonthlyFee, long TotalAmount, int? RandomQuota = null);

/// <summary>A monthly pass to register (drafted by Navi, created only after the user taps Confirm).</summary>
public sealed record MonthlyPassRequest(int LotId, string PlanType, string PlateNumber, DateOnly StartDate, int Months);

/// <summary>A registered monthly pass, still waiting for payment until <see cref="HoldExpiresAt"/>.</summary>
public sealed record MonthlyPassInfo(string Code, string LotName, string PlanType, DateOnly StartDate, DateOnly EndDate, long TotalAmount,
    DateTimeOffset? HoldExpiresAt);

public sealed record FeeQuote(int LotId, string LotName, int DurationMinutes, decimal Amount, IReadOnlyList<string> Breakdown);

public sealed record CancellationQuote(ReservationInfo Reservation, int RefundPercent, decimal RefundAmount, string Note);

/// <summary>One payment of the user (Payment service history); Status is already the Vietnamese word shown to the user.</summary>
public sealed record PaymentRecord(DateTimeOffset At, decimal Amount, string Status);

public sealed record PolicyInfo(string Topic, string Title, string Content);

public sealed record BackendResult<T>(bool Success, T? Value, string? ErrorCode, string? ErrorMessage)
{
    public static BackendResult<T> Ok(T value) => new(true, value, null, null);
    public static BackendResult<T> Fail(string errorCode, string errorMessage) => new(false, default, errorCode, errorMessage);
}
