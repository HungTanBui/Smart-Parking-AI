using SmartParking.Assistant.Application.Knowledge;
namespace SmartParking.Assistant.Infrastructure.Backend.Mock;

internal sealed class MockLot
{
    public required int Id { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public required string Address { get; init; }
    public required double Latitude { get; init; }
    public required double Longitude { get; init; }
    public required int TotalCapacity { get; init; }
    public required int AvailableSpots { get; set; }
    public required decimal HourlyRate { get; init; }
    /// <summary>0 = the lot isn't open overnight.</summary>
    public required decimal OvernightRate { get; init; }
    /// <summary>null = 24/7.</summary>
    public TimeOnly? Opens { get; init; }
    public TimeOnly? Closes { get; init; }
    public bool HasEvCharging { get; init; }
    public bool HasCoveredRoof { get; init; }
    public bool HasElevator { get; init; }

    /// <summary>Vehicle types the lot accepts (<see cref="VehicleCategories"/>). Default: 4–7 seat cars only.</summary>
    public IReadOnlyList<string> VehicleTypes { get; init; } = [VehicleCategories.Car];
    public bool AcceptsCars => VehicleTypes.Contains(VehicleCategories.Car);
    public string? Area { get; init; }
    public string? Phone { get; init; }
    public double? Rating { get; init; }
    public int ReviewCount { get; init; }
    public required Queue<string> FreeSlotCodes { get; init; }

    public string? PriceNote { get; init; }
    public string? OvernightNote { get; init; }
    public string? Rules { get; init; }
    public bool UsesNguyenHueTariff { get; init; }

    /// <summary>Live state from the real Backend (hybrid mode): per-floor counts, or "couldn't fetch" so the count isn't shown.</summary>
    public IReadOnlyList<FloorAvailability>? LiveFloors { get; set; }
    public bool SpotsUnknown { get; set; }
}

internal sealed record MockVehicle(string UserId, string PlateNumber, string VehicleType, string Brand, string Model, string Color, bool IsElectric);

internal sealed record MockSession(int Id, string PlateNumber, int LotId, string Floor, string SlotCode, DateTimeOffset CheckInTime,
    SpotObservation? Camera = null);

internal sealed class MockReservation
{
    public required int Id { get; init; }
    public required string UserId { get; init; }
    public required string PlateNumber { get; init; }
    public required int LotId { get; init; }
    public required string SlotCode { get; init; }
    public required DateTimeOffset StartTime { get; init; }
    public required int DurationMinutes { get; init; }
    public DateTimeOffset? HoldExpiresAt { get; set; }
    public required string Status { get; set; }
    public bool IsPaid { get; set; }
    public decimal EstimatedFee { get; init; }
}

/// <summary>
/// FIXED sample data (no randomness) so tests are repeatable – SRS: "controlled sample data generation".
/// Includes edge cases: a full lot (Saigon Centre), a lot not open 24/7 (Tao Đàn), a reservation awaiting payment.
/// </summary>
internal static class MockParkingSeed
{
    public static List<MockLot> Lots() =>
    [
        new()
        {
            Id = 1, Code = "LOT-Q1-VINCOM", Name = "Bãi đỗ Vincom Center Đồng Khởi",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Van], Area = "TP.HCM – Quận 1",
            Address = "72 Lê Thánh Tôn, Bến Nghé, Quận 1, TP.HCM",
            Latitude = 10.778200, Longitude = 106.701900,
            TotalCapacity = 500, AvailableSpots = 128, HourlyRate = 20000, OvernightRate = 50000,
            HasEvCharging = true, HasCoveredRoof = true, HasElevator = true,
            FreeSlotCodes = Slots("B1-A", 3, 12)
        },
        new()
        {
            Id = 2, Code = "LOT-TB-TSN", Name = "Nhà xe Sân bay Tân Sơn Nhất",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Van], Area = "TP.HCM – Tân Bình",
            Address = "Đường Trường Sơn, Phường 2, Tân Bình, TP.HCM",
            Latitude = 10.814100, Longitude = 106.664700,
            TotalCapacity = 1200, AvailableSpots = 342, HourlyRate = 25000, OvernightRate = 70000,
            HasEvCharging = true, HasCoveredRoof = true, HasElevator = true,
            FreeSlotCodes = Slots("T1-", 101, 20)
        },
        new()
        {
            Id = 3, Code = "LOT-Q1-TAODAN", Name = "Bãi đỗ Công viên Tao Đàn",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Motorbike], Area = "TP.HCM – Quận 1",
            Address = "Đường Trương Định, Bến Thành, Quận 1, TP.HCM",
            Latitude = 10.774500, Longitude = 106.692300,
            TotalCapacity = 200, AvailableSpots = 17, HourlyRate = 15000, OvernightRate = 0,
            Opens = new TimeOnly(5, 0), Closes = new TimeOnly(23, 0),
            HasEvCharging = false, HasCoveredRoof = false, HasElevator = false,
            FreeSlotCodes = Slots("TD-", 21, 10)
        },
        new()
        {
            Id = 4, Code = "LOT-Q1-SGCENTRE", Name = "Bãi đỗ Saigon Centre",
            VehicleTypes = [VehicleCategories.Car], Area = "TP.HCM – Quận 1",
            Address = "65 Lê Lợi, Bến Nghé, Quận 1, TP.HCM",
            Latitude = 10.772900, Longitude = 106.701000,
            TotalCapacity = 350, AvailableSpots = 0, HourlyRate = 25000, OvernightRate = 60000,
            HasEvCharging = false, HasCoveredRoof = true, HasElevator = true,
            FreeSlotCodes = new Queue<string>()
        },
        new()
        {
            Id = 5, Code = "LOT-BT-L81", Name = "Bãi đỗ Landmark 81",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Van], Area = "TP.HCM – Bình Thạnh",
            Address = "720A Điện Biên Phủ, Phường 22, Bình Thạnh, TP.HCM",
            Latitude = 10.795000, Longitude = 106.721800,
            TotalCapacity = 800, AvailableSpots = 256, HourlyRate = 20000, OvernightRate = 50000,
            HasEvCharging = true, HasCoveredRoof = true, HasElevator = true,
            FreeSlotCodes = Slots("B2-C", 1, 15)
        },

        // ── Tăng Nhơn Phú / Long Bình cluster (Thủ Đức City) – simulates garages registered in the system ──
        // REAL (Google Maps, taken 30/09/2026): name, address, coordinates, phone, rating, opening hours.
        // SIMULATED: capacity, free spots, price, amenities (Google doesn't have them). "Hours unknown" on Maps → treated as 24/7.
        new()
        {
            Id = 6, Code = "LOT-TNP-HOANGQUAN2", Name = "Bãi Gửi Giữ Xe Ô Tô Hoàng Quân 2",
            VehicleTypes = [VehicleCategories.Car], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "VR64+MW5, Tăng Nhơn Phú, TP. Thủ Đức, TP.HCM",
            Latitude = 10.8616334, Longitude = 106.8073597,
            Phone = "+84 939 993 111", Rating = 5.0, ReviewCount = 2,
            TotalCapacity = 60, AvailableSpots = 18, HourlyRate = 20000, OvernightRate = 50000,
            HasEvCharging = false, HasCoveredRoof = true, HasElevator = false,
            FreeSlotCodes = Slots("HQ-", 1, 18)
        },
        new()
        {
            Id = 7, Code = "LOT-TNP-ANKHANG", Name = "Bãi Giữ Xe An Khang",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Motorbike], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "126 Cầu Xây, Tăng Nhơn Phú, TP. Thủ Đức, TP.HCM",
            Latitude = 10.8551586, Longitude = 106.8113977,
            Phone = "+84 823 060 608", Rating = 4.5, ReviewCount = 2,
            TotalCapacity = 40, AvailableSpots = 7, HourlyRate = 15000, OvernightRate = 40000,
            HasEvCharging = false, HasCoveredRoof = true, HasElevator = false,
            FreeSlotCodes = Slots("AK-", 1, 7)
        },
        new()
        {
            Id = 8, Code = "LOT-TNP-ANTOANQUOC", Name = "Bãi xe an toàn quốc",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Van], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "98 QL1A, Tăng Nhơn Phú, TP. Thủ Đức, TP.HCM",
            Latitude = 10.865204, Longitude = 106.800639,
            TotalCapacity = 80, AvailableSpots = 35, HourlyRate = 15000, OvernightRate = 40000,
            HasEvCharging = false, HasCoveredRoof = false, HasElevator = false,
            FreeSlotCodes = Slots("ATQ-", 1, 20)
        },
        new()
        {
            Id = 9, Code = "LOT-TNP-20K", Name = "Bãi gửi xe 20k/Chiếc",
            VehicleTypes = [VehicleCategories.Car], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "VR72+6HJ, Khu phố 1, Tăng Nhơn Phú, TP. Thủ Đức, TP.HCM",
            Latitude = 10.8630875, Longitude = 106.8013906,   // decoded from Plus Code VR72+6HJ
            Rating = 1.0, ReviewCount = 1,
            TotalCapacity = 30, AvailableSpots = 9, HourlyRate = 20000, OvernightRate = 20000,
            HasEvCharging = false, HasCoveredRoof = false, HasElevator = false,
            FreeSlotCodes = Slots("K20-", 1, 9)
        },
        new()
        {
            Id = 10, Code = "LOT-LB-HOANGHUUNAM", Name = "Bãi giữ xe ô tô 24/24",
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Van], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "458 Hoàng Hữu Nam, Long Bình, TP. Thủ Đức, TP.HCM",
            Latitude = 10.8706175, Longitude = 106.8143118,
            Phone = "+84 903 908 159", Rating = 5.0, ReviewCount = 1,
            TotalCapacity = 50, AvailableSpots = 22, HourlyRate = 20000, OvernightRate = 50000,
            HasEvCharging = false, HasCoveredRoof = false, HasElevator = false,
            FreeSlotCodes = Slots("HHN-", 1, 20)
        },
        new()
        {
            Id = 11, Code = "LOT-TNP-TANHOA2", Name = "Bãi giữ xe ô tô Tân Hòa 2",
            VehicleTypes = [VehicleCategories.Car], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "21/1 Đ. Tân Hòa 2, Tăng Nhơn Phú, TP. Thủ Đức, TP.HCM",
            Latitude = 10.8530131, Longitude = 106.7844900,
            Phone = "+84 903 785 807", Rating = 5.0, ReviewCount = 3,
            Opens = new TimeOnly(5, 30), Closes = new TimeOnly(22, 0),
            TotalCapacity = 35, AvailableSpots = 4, HourlyRate = 15000, OvernightRate = 0,
            HasEvCharging = false, HasCoveredRoof = true, HasElevator = false,
            FreeSlotCodes = Slots("TH-", 1, 4)
        },
        new()
        {
            Id = 12, Code = "LOT-TNP-KTX", Name = "Nhà Xe KTX",
            VehicleTypes = [VehicleCategories.Motorbike], Area = "TP.HCM – Thủ Đức (gần ĐH FPT)",
            Address = "RQVW+G4F, Tăng Nhơn Phú, TP. Thủ Đức, TP.HCM (utc2.edu.vn)",
            Latitude = 10.8438028, Longitude = 106.7953092,
            Phone = "+84 943 282 816", Rating = 5.0, ReviewCount = 1,
            Opens = new TimeOnly(6, 0), Closes = new TimeOnly(23, 0),
            TotalCapacity = 300, AvailableSpots = 120, HourlyRate = 5000, OvernightRate = 0,
            HasEvCharging = false, HasCoveredRoof = true, HasElevator = false,
            FreeSlotCodes = Slots("KTX-", 1, 20)
        }
    ];

    public static List<MockVehicle> Vehicles() =>
    [
        new("user001", "51K-123.45", "Car", "VinFast", "VF 8", "Trắng", IsElectric: true),
        new("user001", "30A-678.90", "Car", "Toyota", "Vios", "Bạc", IsElectric: false),
        new("user002", "51F-654.32", "Car", "Mazda", "CX-5", "Đỏ", IsElectric: false),
        new("user003", "30G-888.88", "SUV", "Mercedes-Benz", "GLC 300", "Xám", IsElectric: false),
        new("user003", "51B-246.80", "Van", "Ford", "Transit 16 chỗ", "Bạc", IsElectric: false)
    ];

    public static List<MockSession> Sessions(DateTimeOffset now) =>
    [
        new(1, "51K-123.45", LotId: 1, Floor: "Tầng hầm B1", SlotCode: "B1-A02", CheckInTime: now.AddMinutes(-135),
            Camera: new("B1-A02", "Ok", now.AddMinutes(-3))),
        new(2, "30G-888.88", LotId: 2, Floor: "Tầng 2 nhà xe", SlotCode: "T2-201", CheckInTime: now.AddMinutes(-320)),
        // The camera sees the car in a spot someone else reserved (vision: WrongVehicle at AK-11) – demo of a wrong-spot warning.
        new(3, "51F-654.32", LotId: 7, Floor: "Khu mái che", SlotCode: "AK-08", CheckInTime: now.AddMinutes(-75),
            Camera: new("AK-11", "WrongVehicle", now.AddMinutes(-2)))
    ];

    public static List<MockReservation> Reservations(DateTimeOffset now)
    {
        var tomorrow8am = new DateTimeOffset(now.Date.AddDays(1).AddHours(8), now.Offset);
        return
        [
            new()
            {
                Id = 1, UserId = "user001", PlateNumber = "51K-123.45", LotId = 1, SlotCode = "B1-A01",
                StartTime = now.AddDays(-1).AddHours(-3), DurationMinutes = 120,
                Status = ReservationStatus.Completed, IsPaid = true, EstimatedFee = 40000
            },
            new()
            {
                Id = 2, UserId = "user001", PlateNumber = "30A-678.90", LotId = 2, SlotCode = "T1-099",
                StartTime = tomorrow8am, DurationMinutes = 180,
                Status = ReservationStatus.Confirmed, IsPaid = true, EstimatedFee = 75000
            },
            new()
            {
                Id = 3, UserId = "user002", PlateNumber = "51F-654.32", LotId = 5, SlotCode = "B2-C00",
                StartTime = now.AddHours(2), DurationMinutes = 60, HoldExpiresAt = now.AddMinutes(10),
                Status = ReservationStatus.PendingPayment, IsPaid = false, EstimatedFee = 20000
            }
        ];
    }

    // Same text as the real tool reads (knowledge/policies), so Mock and Hybrid never disagree on a policy.
    public static List<PolicyInfo> Policies() =>
        new PolicyRetriever().Current(DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)))
            .GroupBy(c => c.DocKey)
            .Select(g => new PolicyInfo(g.First().Topic, g.First().DocTitle, string.Join(" ", g.Select(c => c.Content.Replace('\n', ' ')))))
            .ToList();

    /// <summary>[B5] An "awaiting payment" debt (US-6.3) – user003 is locked out of reservations to demo ACCOUNT_LOCKED_UNPAID.</summary>
    public static readonly IReadOnlyDictionary<string, decimal> UnpaidDebts = new Dictionary<string, decimal> { ["user003"] = 45000 };

    /// <summary>[B3/B4/B7] Monthly passes, debt, receipts per user – one scenario per user for demos/data generation.</summary>
    public static AccountSummary Account(string userId, DateTimeOffset now, Func<int, string> lotName)
    {
        List<OutstandingPaymentInfo> debts = UnpaidDebts.TryGetValue(userId, out var debt)
            ? [new(debt, "Ra bãi lúc mất mạng, chưa thanh toán được", now.AddDays(-3).AddHours(-2))]
            : [];
        var today = new DateTimeOffset(now.Date, now.Offset);
        return userId switch
        {
            // user001: valid random-spot monthly pass + recent receipts.
            "user001" => new AccountSummary(
                [new(lotName(1), "random", "51K-123.45", today.AddDays(-18), today.AddDays(12), null)],
                debts, debts.Count > 0,
                [
                    new(lotName(1), 1_500_000, "MoMo", now.AddDays(-18), "Vé tháng chỗ ngẫu nhiên"),
                    new(lotName(3), 45_000, "VNPay", now.AddDays(-5), "Gửi xe 2 giờ 15 phút"),
                    new(lotName(5), 60_000, "ZaloPay", now.AddDays(-2), "Đặt chỗ 2 giờ")
                ]),
            // user002: fixed-spot monthly pass expired 2 days ago.
            "user002" => new AccountSummary(
                [new(lotName(7), "reserved_24_7", "51F-654.32", today.AddDays(-32), today.AddDays(-2), "AK-08")],
                debts, debts.Count > 0,
                [new(lotName(7), 2_250_000, "VNPay", now.AddDays(-32), "Vé tháng chỗ cố định 24/7")]),
            // user003: no monthly pass, outstanding debt → locked out of reservations (ACCOUNT_LOCKED_UNPAID).
            _ => new AccountSummary([], debts, debts.Count > 0, [new(lotName(2), 30_000, "MoMo", now.AddDays(-9), "Gửi xe 1 giờ 30 phút")])
        };
    }

    /// <summary>[B2] Splits a lot's spots across floors – derived from lot data so reruns give the same result.</summary>
    public static IReadOnlyList<FloorAvailability> Floors(MockLot lot)
    {
        if (lot.LiveFloors is not null || lot.SpotsUnknown) return lot.LiveFloors ?? [];
        string[] names = lot.TotalCapacity >= 200 ? ["Tầng hầm B1", "Tầng hầm B2", "Tầng trệt"]
            : lot.TotalCapacity >= 60 ? ["Tầng hầm B1", "Tầng trệt"]
            : ["Tầng trệt"];
        var available = Math.Max(0, lot.AvailableSpots);
        return names.Select((name, i) => new FloorAvailability(name,
            available / names.Length + (i < available % names.Length ? 1 : 0),
            lot.TotalCapacity / names.Length + (i < lot.TotalCapacity % names.Length ? 1 : 0))).ToList();
    }

    /// <summary>[B3] Monthly passes: paid lots that take cars only; total quota ≤ 30% of spots (US-4.5).</summary>
    public static IReadOnlyList<MonthlyPlan> MonthlyPlans(MockLot lot)
    {
        if (lot.UsesNguyenHueTariff) return NguyenHueLot.MonthlyPlans(lot);
        var quota = lot.TotalCapacity * 30 / 100;
        if (lot.HourlyRate <= 0 || quota < 2 || !lot.VehicleTypes.Contains(VehicleCategories.Car)) return [];
        var remaining = quota / 3 + lot.Id % 3;
        return
        [
            new("random", lot.HourlyRate * 100, remaining),
            new("reserved_24_7", lot.HourlyRate * 150, remaining / 2)
        ];
    }

    private static Queue<string> Slots(string prefix, int from, int count) =>
        new(Enumerable.Range(from, count).Select(n => $"{prefix}{n:00}"));
}
