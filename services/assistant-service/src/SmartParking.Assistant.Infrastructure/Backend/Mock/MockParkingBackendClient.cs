using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Backend.Mock;

/// <summary>
/// In-memory mock Backend for developing the assistant while the real Backend (gRPC) isn't ready.
/// Simulates the business rules the real Backend must enforce: vehicle/reservation ownership,
/// duration limits, opening hours, full lots, overlaps, the 15-minute hold expiry.
/// Every read/write goes through one lock, so concurrent requests are safe.
/// </summary>
public sealed class MockParkingBackendClient : IParkingBackendClient
{
    private const int MinDurationMinutes = 30;
    private const int MaxDurationMinutes = 7 * 24 * 60;
    private const int MaxFeeEstimateMinutes = 7 * 24 * 60;
    private const int HoldMinutes = 15;
    private const int MaxAdvanceBookingDays = 30;
    private const double EarthRadiusKm = 6371.0;

    private readonly object _sync = new();
    private readonly List<MockLot> _lots;
    private readonly List<MockVehicle> _vehicles;
    private List<MockSession> _sessions;
    private List<MockReservation> _reservations;
    private TimeSpan _seedSkew;
    private readonly List<PolicyInfo> _policies;
    private int _nextReservationId;

    public MockParkingBackendClient(IOptions<MockDataOptions> options, ILogger<MockParkingBackendClient> logger)
    {
        var now = VietnamTime.Now;
        var config = options.Value;

        // The 12 fixed lots (ids 1–12) stay the same so test scenarios are repeatable;
        // the rest are generated from real places. The seed is logged so a run can be reproduced.
        _lots = MockParkingSeed.Lots();
        var seed = config.Seed ?? Random.Shared.Next();
        var catalogPath = Path.Combine(AppContext.BaseDirectory, config.CatalogPath);
        var catalog = PlaceCatalog.Load(catalogPath);
        if (catalog is null)
        {
            logger.LogWarning("Real-place catalogue not found ({Path}) → using the 12 fixed lots only.", catalogPath);
        }
        else
        {
            var generated = MockParkingGenerator.Generate(catalog, new Random(seed), _lots.Max(l => l.Id) + 1,
                config.IncludeRealPlaces, config.IncludeCampusLots);
            _lots.AddRange(generated);
            logger.LogInformation(
                "Mock data: {Total} lots ({Fixed} fixed + {Generated} generated) – seed={Seed}. Set MockData:Seed={Seed} to reproduce.",
                _lots.Count, _lots.Count - generated.Count, generated.Count, seed, seed);
        }

        // The system's own lot replaces a same-named mock place (a "Bãi Xe Nguyễn Huệ" in Nội Bài) so asking for it by name finds one lot.
        var backendLot = NguyenHueLot.Create();
        _lots.RemoveAll(l => TextSearch.Fold(l.Name) == TextSearch.Fold(backendLot.Name));
        _lots.Add(backendLot);
        _vehicles = MockParkingSeed.Vehicles();
        _sessions = MockParkingSeed.Sessions(now);
        _reservations = MockParkingSeed.Reservations(now);
        _policies = MockParkingSeed.Policies();
        _nextReservationId = _reservations.Max(r => r.Id) + 1;
        _seedSkew = VietnamTime.Skew;
    }

    /// <summary>
    /// Sample sessions/reservations are relative to "now". When the data generator (Development only) simulates another time
    /// via <see cref="VietnamTime.TravelTo"/>, rebuild them for that time. In normal runs the offset is always 0 → nothing happens.
    /// </summary>
    private void SyncClock()
    {
        var skew = VietnamTime.Skew;
        if ((skew - _seedSkew).Duration() < TimeSpan.FromMinutes(1)) return;
        var now = VietnamTime.Now;
        _sessions = MockParkingSeed.Sessions(now);
        _reservations = MockParkingSeed.Reservations(now);
        _nextReservationId = _reservations.Max(r => r.Id) + 1;
        _seedSkew = skew;
    }

    // ── Parking lots ────────────────────────────────────────────

    public Task<IReadOnlyList<NearbyLot>> SearchNearbyLotsAsync(GeoPoint origin, double radiusKm, CancellationToken ct)
    {
        lock (_sync)
        {
            var now = VietnamTime.Now;
            IReadOnlyList<NearbyLot> result = _lots
                .Select(l => new NearbyLot(ToInfo(l, now), HaversineKm(origin.Latitude, origin.Longitude, l.Latitude, l.Longitude)))
                .Where(n => n.DistanceKm <= radiusKm)
                .OrderBy(n => n.DistanceKm)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<ParkingLotInfo>> GetParkingLotsAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            var now = VietnamTime.Now;
            IReadOnlyList<ParkingLotInfo> result = _lots.Select(l => ToInfo(l, now)).ToList();
            return Task.FromResult(result);
        }
    }

    public Task<ParkingLotInfo?> GetParkingLotAsync(int lotId, CancellationToken ct)
    {
        lock (_sync)
        {
            var lot = _lots.FirstOrDefault(l => l.Id == lotId);
            return Task.FromResult(lot is null ? null : ToInfo(lot, VietnamTime.Now));
        }
    }

    public Task<IReadOnlyList<PolicyInfo>> GetPoliciesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PolicyInfo>>(_policies);

    // The mock lots have counts only, no slot layout to point at.
    public Task<IReadOnlyList<LotSlot>> GetLotSlotsAsync(int lotId, CancellationToken ct) =>
        throw new BackendFeatureUnavailableException("gợi ý ô đỗ cụ thể");

    public Task<BackendResult<FeeQuote>> EstimateFeeAsync(int lotId, DateTimeOffset start, int durationMinutes, bool isGuest, CancellationToken ct)
    {
        lock (_sync)
        {
            var lot = _lots.FirstOrDefault(l => l.Id == lotId);
            if (lot is null)
                return Task.FromResult(BackendResult<FeeQuote>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{lotId}."));
            if (durationMinutes is <= 0 or > MaxFeeEstimateMinutes)
                return Task.FromResult(BackendResult<FeeQuote>.Fail("INVALID_DURATION", "Thời lượng ước tính phải từ 1 phút đến 7 ngày."));

            var quote = lot.UsesNguyenHueTariff
                ? NguyenHueLot.Calculate(lot, start, durationMinutes)
                : MockFeeCalculator.Calculate(lot, start, durationMinutes, isGuest, applyGracePeriod: true);
            return Task.FromResult(BackendResult<FeeQuote>.Ok(quote));
        }
    }

    // ── Personal data ───────────────────────────────────────────

    public Task<UserProfile?> GetProfileAsync(string userId, CancellationToken ct) => Task.FromResult<UserProfile?>(null);

    public Task<IReadOnlyList<VehicleInfo>> GetUserVehiclesAsync(string userId, CancellationToken ct)
    {
        lock (_sync)
        {
            IReadOnlyList<VehicleInfo> result = _vehicles
                .Where(v => v.UserId == userId)
                .Select(v => new VehicleInfo(v.PlateNumber, v.VehicleType, v.Brand, v.Model, v.Color, v.IsElectric))
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<ParkingSessionInfo>> GetActiveSessionsAsync(string userId, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            var now = VietnamTime.Now;
            var plates = _vehicles.Where(v => v.UserId == userId).Select(v => PlateNumber.Normalize(v.PlateNumber)).ToHashSet();

            IReadOnlyList<ParkingSessionInfo> result = _sessions
                .Where(s => plates.Contains(PlateNumber.Normalize(s.PlateNumber)))
                .Select(s =>
                {
                    var lot = _lots.First(l => l.Id == s.LotId);
                    var minutes = Math.Max(1, (int)Math.Ceiling((now - s.CheckInTime).TotalMinutes));
                    var fee = MockFeeCalculator.Calculate(lot, s.CheckInTime, minutes, isGuest: false, applyGracePeriod: true);
                    return new ParkingSessionInfo(s.Id, s.PlateNumber, lot.Id, lot.Name, s.Floor, s.SlotCode, s.CheckInTime, fee.Amount, s.Camera);
                })
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<ReservationInfo>> GetUserReservationsAsync(string userId, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            ExpireStaleHolds(VietnamTime.Now);
            IReadOnlyList<ReservationInfo> result = _reservations
                .Where(r => r.UserId == userId)
                .OrderByDescending(r => r.StartTime)
                .Select(ToInfo)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public async Task<IReadOnlyList<ReservationInfo>> GetRecentReservationsAsync(string userId, int count, CancellationToken ct) =>
        (await GetUserReservationsAsync(userId, ct)).Take(count).ToList();

    public async Task<ReservationInfo?> FindReservationByCodeAsync(string userId, string code, CancellationToken ct) =>
        (await GetUserReservationsAsync(userId, ct)).FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));

    // ── Reserve / cancel ────────────────────────────────────────

    public Task<AccountSummary> GetAccountAsync(string userId, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            string LotName(int id) => _lots.First(l => l.Id == id).Name;
            return Task.FromResult(MockParkingSeed.Account(userId, VietnamTime.Now, LotName));
        }
    }

    // Simulated money data for the Demo page: the account's receipts are its payments, a fixed balance and unread count
    public Task<decimal> GetWalletBalanceAsync(string userId, CancellationToken ct) => Task.FromResult(150_000m);

    public async Task<IReadOnlyList<PaymentRecord>> GetRecentPaymentsAsync(string userId, int count, CancellationToken ct) =>
        (await GetAccountAsync(userId, ct)).Receipts.OrderByDescending(r => r.PaidAt).Take(count)
            .Select(r => new PaymentRecord(r.PaidAt, r.Amount, "thành công")).ToList();

    public Task<int> GetUnreadNotificationCountAsync(string userId, CancellationToken ct) => Task.FromResult(2);

    public Task<BackendResult<ReservationDraft>> ValidateReservationAsync(string userId, ReservationRequest request, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            var now = VietnamTime.Now;
            ExpireStaleHolds(now);
            return Task.FromResult(Validate(userId, request, now));
        }
    }

    public Task<BackendResult<ReservationInfo>> CreateReservationAsync(string userId, ReservationRequest request, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            var now = VietnamTime.Now;
            ExpireStaleHolds(now);

            // Re-validate inside the lock: data may have changed since the draft was made (lot just filled up...).
            var validation = Validate(userId, request, now);
            if (!validation.Success)
                return Task.FromResult(BackendResult<ReservationInfo>.Fail(validation.ErrorCode!, validation.ErrorMessage!));

            var draft = validation.Value!;
            var lot = _lots.First(l => l.Id == request.LotId);
            var slot = lot.FreeSlotCodes.Count > 0 ? lot.FreeSlotCodes.Dequeue() : $"{lot.Code}-AUTO";
            lot.AvailableSpots--;

            var reservation = new MockReservation
            {
                Id = _nextReservationId++,
                UserId = userId,
                PlateNumber = draft.PlateNumber,
                LotId = lot.Id,
                SlotCode = slot,
                StartTime = draft.StartTime,
                DurationMinutes = request.DurationMinutes,
                HoldExpiresAt = now.AddMinutes(HoldMinutes),
                Status = ReservationStatus.PendingPayment,
                IsPaid = false,
                EstimatedFee = draft.Fee.Amount
            };
            _reservations.Add(reservation);
            return Task.FromResult(BackendResult<ReservationInfo>.Ok(ToInfo(reservation)));
        }
    }

    public Task<BackendResult<CancellationQuote>> PreviewCancellationAsync(string userId, int reservationId, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            var now = VietnamTime.Now;
            ExpireStaleHolds(now);
            return Task.FromResult(QuoteCancellation(userId, reservationId, now, out _));
        }
    }

    public Task<BackendResult<CancellationQuote>> CancelReservationAsync(string userId, int reservationId, CancellationToken ct)
    {
        lock (_sync)
        {
            SyncClock();
            var now = VietnamTime.Now;
            ExpireStaleHolds(now);

            var quote = QuoteCancellation(userId, reservationId, now, out var reservation);
            if (!quote.Success || reservation is null) return Task.FromResult(quote);

            reservation.Status = ReservationStatus.Cancelled;
            reservation.HoldExpiresAt = null;
            ReleaseSpot(reservation);

            var cancelled = quote.Value! with { Reservation = ToInfo(reservation) };
            return Task.FromResult(BackendResult<CancellationQuote>.Ok(cancelled));
        }
    }

    // ── Business rules (must be called inside the lock) ─────────

    private BackendResult<ReservationDraft> Validate(string userId, ReservationRequest request, DateTimeOffset now)
    {
        if (request.DurationMinutes < MinDurationMinutes)
            return BackendResult<ReservationDraft>.Fail("DURATION_TOO_SHORT", "Thời lượng đặt chỗ tối thiểu là 30 phút.");
        if (request.DurationMinutes > MaxDurationMinutes)
            return BackendResult<ReservationDraft>.Fail("DURATION_TOO_LONG", "Thời lượng đặt chỗ tối đa là 7 ngày.");

        var start = request.StartTime.ToVietnam();
        if (start < now.AddMinutes(-5))
            return BackendResult<ReservationDraft>.Fail("START_IN_PAST", "Thời gian bắt đầu đã qua.");
        if (start > now.AddDays(MaxAdvanceBookingDays))
            return BackendResult<ReservationDraft>.Fail("START_TOO_FAR", $"Chỉ đặt trước tối đa {MaxAdvanceBookingDays} ngày.");

        var lot = _lots.FirstOrDefault(l => l.Id == request.LotId);
        if (lot is null)
            return BackendResult<ReservationDraft>.Fail("LOT_NOT_FOUND", $"Không tìm thấy bãi đỗ #{request.LotId}.");

        var vehicle = _vehicles.FirstOrDefault(v => v.UserId == userId && PlateNumber.AreEqual(v.PlateNumber, request.PlateNumber));
        if (vehicle is null)
            // Never echo an unowned plate back to the user.
            return BackendResult<ReservationDraft>.Fail("VEHICLE_NOT_OWNED", "Biển số bạn nhập không có trong danh sách xe đã đăng ký của bạn.");

        var category = VehicleCategories.FromVehicleType(vehicle.VehicleType);
        if (!lot.VehicleTypes.Contains(category))
            return BackendResult<ReservationDraft>.Fail("VEHICLE_TYPE_NOT_SUPPORTED",
                $"{lot.Name} không nhận {VehicleCategories.Label(category)} (chỉ nhận: {string.Join(", ", lot.VehicleTypes.Select(VehicleCategories.Label))}).");

        var end = start.AddMinutes(request.DurationMinutes);
        if (lot.Opens is { } open && lot.Closes is { } close)
        {
            var opening = new DateTimeOffset(start.Date.Add(open.ToTimeSpan()), start.Offset);
            var closing = new DateTimeOffset(start.Date.Add(close.ToTimeSpan()), start.Offset);
            if (start < opening || end > closing)
                return BackendResult<ReservationDraft>.Fail("OUTSIDE_OPERATING_HOURS",
                    $"{lot.Name} chỉ mở cửa {open:HH\\:mm}–{close:HH\\:mm}, khung giờ đặt phải nằm trong giờ mở cửa.");
        }

        if (lot.AvailableSpots <= 0)
            return BackendResult<ReservationDraft>.Fail("LOT_FULL", $"{lot.Name} hiện đã đầy.");

        var overlapping = _reservations.Any(r =>
            PlateNumber.AreEqual(r.PlateNumber, vehicle.PlateNumber)
            && r.Status is ReservationStatus.PendingPayment or ReservationStatus.Confirmed
            && r.StartTime < end && start < r.StartTime.AddMinutes(r.DurationMinutes));
        if (overlapping)
            return BackendResult<ReservationDraft>.Fail("OVERLAPPING_RESERVATION", $"Xe {vehicle.PlateNumber} đã có đặt chỗ trùng khung giờ này.");

        // [B5] Outstanding debt (US-6.3) – checked last so lot/vehicle errors are reported first.
        if (MockParkingSeed.UnpaidDebts.TryGetValue(userId, out var debt))
            return BackendResult<ReservationDraft>.Fail("ACCOUNT_LOCKED_UNPAID",
                $"Tài khoản còn khoản phí chưa thanh toán {Money.Format(debt)}, nên tạm thời chưa đặt chỗ được. Bạn thanh toán xong là đặt được ngay.");

        var fee = MockFeeCalculator.Calculate(lot, start, request.DurationMinutes, isGuest: false, applyGracePeriod: false);
        return BackendResult<ReservationDraft>.Ok(new ReservationDraft(ToInfo(lot, now), vehicle.PlateNumber, start, end, fee));
    }

    private BackendResult<CancellationQuote> QuoteCancellation(string userId, int reservationId, DateTimeOffset now, out MockReservation? reservation)
    {
        // "Doesn't exist" and "belongs to someone else" look the same, to prevent ID probing.
        reservation = _reservations.FirstOrDefault(r => r.Id == reservationId && r.UserId == userId);
        if (reservation is null)
            return BackendResult<CancellationQuote>.Fail("RESERVATION_NOT_FOUND", $"Không tìm thấy đặt chỗ #{reservationId} trong tài khoản của bạn.");

        if (reservation.Status is not (ReservationStatus.PendingPayment or ReservationStatus.Confirmed))
            return BackendResult<CancellationQuote>.Fail("RESERVATION_NOT_CANCELLABLE",
                $"Đặt chỗ #{reservationId} đang ở trạng thái {reservation.Status}, không thể huỷ.");

        var info = ToInfo(reservation);
        if (!reservation.IsPaid)
            return BackendResult<CancellationQuote>.Ok(new CancellationQuote(info, 0, 0, "Đặt chỗ chưa thanh toán nên không phát sinh hoàn tiền."));

        var refundPercent = reservation.StartTime - now > TimeSpan.FromHours(1) ? 100 : 0;
        var note = refundPercent == 100
            ? "Huỷ trước giờ bắt đầu hơn 1 tiếng: hoàn 100%, xử lý trong 3–5 ngày làm việc."
            : "Huỷ trong vòng 1 tiếng trước giờ bắt đầu: không hoàn phí.";
        return BackendResult<CancellationQuote>.Ok(new CancellationQuote(info, refundPercent, reservation.EstimatedFee * refundPercent / 100m, note));
    }

    private void ExpireStaleHolds(DateTimeOffset now)
    {
        foreach (var r in _reservations.Where(r => r.Status == ReservationStatus.PendingPayment && r.HoldExpiresAt < now))
        {
            r.Status = ReservationStatus.Expired;
            r.HoldExpiresAt = null;
            ReleaseSpot(r);
        }
    }

    private void ReleaseSpot(MockReservation reservation)
    {
        var lot = _lots.FirstOrDefault(l => l.Id == reservation.LotId);
        if (lot is null) return;
        lot.AvailableSpots = Math.Min(lot.TotalCapacity, lot.AvailableSpots + 1);
        lot.FreeSlotCodes.Enqueue(reservation.SlotCode);
    }

    private ReservationInfo ToInfo(MockReservation r)
    {
        var lotName = _lots.FirstOrDefault(l => l.Id == r.LotId)?.Name ?? $"Bãi #{r.LotId}";
        return new ReservationInfo(r.Id, r.PlateNumber, r.LotId, lotName, r.SlotCode, r.StartTime,
            r.StartTime.AddMinutes(r.DurationMinutes), r.HoldExpiresAt, r.Status, r.IsPaid, r.EstimatedFee);
    }

    private static ParkingLotInfo ToInfo(MockLot lot, DateTimeOffset now)
    {
        var is24h = lot.Opens is null || lot.Closes is null;
        var nowTime = TimeOnly.FromTimeSpan(now.TimeOfDay);
        var isOpen = is24h || (nowTime >= lot.Opens && nowTime < lot.Closes);
        var hours = is24h ? "24/7" : $"{lot.Opens:HH\\:mm} - {lot.Closes:HH\\:mm}";
        return new ParkingLotInfo(lot.Id, lot.Code, lot.Name, lot.Address, lot.Latitude, lot.Longitude,
            lot.TotalCapacity, lot.AvailableSpots, lot.HourlyRate, lot.OvernightRate, hours, isOpen,
            lot.HasEvCharging, lot.HasCoveredRoof, lot.HasElevator)
        {
            VehicleTypes = lot.VehicleTypes,
            Area = lot.Area,
            Phone = lot.Phone,
            Rating = lot.Rating,
            ReviewCount = lot.ReviewCount,
            Floors = MockParkingSeed.Floors(lot),
            MonthlyPlans = MockParkingSeed.MonthlyPlans(lot),
            SpotsUnknown = lot.SpotsUnknown,
            PriceNote = lot.PriceNote,
            OvernightNote = lot.OvernightNote,
            Rules = lot.Rules
        };
    }

    private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        static double Rad(double deg) => deg * Math.PI / 180.0;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return EarthRadiusKm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
}
