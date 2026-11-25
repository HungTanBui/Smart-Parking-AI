namespace SmartParking.Assistant.Infrastructure.Backend.Mock;

/// <summary>
/// "Bãi xe Nguyễn Huệ" as the frontend lot page shows it (smart-parking-frontend LotDetailSidebar.tsx), for the mock Backend.
/// The real Backend seeds the same lot (code bai-xe-nguyen-hue); the hybrid client reads it from the lot API and only takes
/// <see cref="Id"/>, <see cref="Phone"/> and <see cref="HouseRules"/> from here.
/// </summary>
internal static class NguyenHueLot
{
    // Above the generated mock lots (ids 13 – ~500) so the id never moves when the catalogue changes.
    public const int Id = 100_000;
    public const string Code = "bai-xe-nguyen-hue";
    public const string Phone = "1900 6868";

    /// <summary>House rules from the lot page; the Backend's lot API has no field for them yet.</summary>
    public const string HouseRules =
        "Tốc độ tối đa trong bãi 10 km/h; tắt máy khi dừng đỗ quá 3 phút; không để tài sản có giá trị trên xe khi rời bãi. " +
        "Vé tháng: ra vào không giới hạn 24/7. " +
        "Tổng đài hỗ trợ 1900 6868 (kỹ thuật & bảo vệ trực 24/7). 4 tầng: G, F1, F2, sân thượng; xe cao tối đa 3,8 m.";

    private const decimal FirstBlockPrice = 30_000, NextHourPrice = 10_000, LongStayBlockPrice = 75_000, MonthlyPrice = 1_600_000;
    private const int FreeMinutes = 15, FirstBlockMinutes = 90, HourlyTicketMaxMinutes = 24 * 60, LongStayBlockMinutes = 12 * 60;
    private const decimal PeakSurcharge = 0.20m, LowAvailabilitySurcharge = 0.30m, LowAvailabilityRatio = 0.15m;

    public static MockLot Create() => new()
    {
        Id = Id, Code = Code, Name = "Bãi xe Nguyễn Huệ",
        Area = "TP.HCM – Quận 1",
        Address = "68A Đường Nguyễn Huệ, Phường Bến Nghé, Quận 1, TP. Hồ Chí Minh",
        Latitude = 10.77478, Longitude = 106.70338,   // OpenStreetMap, 68A Nguyễn Huệ
        TotalCapacity = 401, AvailableSpots = 90,
        // Hourly-equivalent of 30.000đ / 90 minutes – only for "max price per hour" filters and sorting; PriceNote is what users see.
        HourlyRate = 20_000, OvernightRate = 0,
        HasCoveredRoof = true, HasElevator = true,
        Phone = Phone, Rating = 4.9, ReviewCount = 875,
        PriceNote = "dưới 15 phút miễn phí; 30.000đ cho 90 phút đầu, sau đó +10.000đ/giờ; " +
                    "giờ cao điểm 07:00–09:00 và 17:00–19:00 (T2–T6) +20%; khi bãi còn dưới 15% chỗ trống +30% (chỉ áp dụng vé lượt theo giờ)",
        OvernightNote = "gửi quá 24 giờ: +75.000đ mỗi 12 giờ",
        Rules = HouseRules,
        UsesNguyenHueTariff = true,
        FreeSlotCodes = new(Enumerable.Range(1, 20).Select(n => $"G-A{n:00}"))
    };

    public static IReadOnlyList<MonthlyPlan> MonthlyPlans(MockLot lot) => [new("random", MonthlyPrice, lot.TotalCapacity * 30 / 100 / 3)];

    /// <summary>Hourly ticket as the lot page lists it; peak surcharge per hour of the stay that falls in the peak windows.</summary>
    public static FeeQuote Calculate(MockLot lot, DateTimeOffset start, int durationMinutes)
    {
        start = start.ToVietnam();
        var breakdown = new List<string>();
        if (durationMinutes < FreeMinutes)
        {
            breakdown.Add("Dưới 15 phút: miễn phí");
            return new FeeQuote(lot.Id, lot.Name, durationMinutes, 0, breakdown);
        }

        // Hourly ticket: [0, 90') = 30.000đ, then each started hour = 10.000đ, up to 24 h.
        var hourlyMinutes = Math.Min(durationMinutes, HourlyTicketMaxMinutes);
        var units = new List<(int From, int To, decimal Price)> { (0, Math.Min(FirstBlockMinutes, hourlyMinutes), FirstBlockPrice) };
        for (var from = FirstBlockMinutes; from < hourlyMinutes; from += 60)
            units.Add((from, Math.Min(from + 60, hourlyMinutes), NextHourPrice));

        var basePrice = units.Sum(u => u.Price);
        var peak = units.Sum(u => u.Price * PeakSurcharge * PeakMinutes(start, u.From, u.To) / (u.To - u.From));
        peak = Math.Round(peak / 1000, MidpointRounding.AwayFromZero) * 1000;

        var lowAvailability = !lot.SpotsUnknown && lot.AvailableSpots < lot.TotalCapacity * LowAvailabilityRatio
            ? basePrice * LowAvailabilitySurcharge : 0;

        var longStayBlocks = durationMinutes > HourlyTicketMaxMinutes
            ? (int)Math.Ceiling((durationMinutes - HourlyTicketMaxMinutes) / (double)LongStayBlockMinutes) : 0;

        breakdown.Add($"30.000đ cho 90 phút đầu" + (units.Count > 1 ? $" + {units.Count - 1} giờ tiếp theo × 10.000đ" : "") + $" = {Money.Format(basePrice)}");
        if (peak > 0) breakdown.Add($"Phụ thu giờ cao điểm +20% cho phần thời gian trong 07:00–09:00 / 17:00–19:00 (T2–T6): +{Money.Format(peak)}");
        if (lowAvailability > 0) breakdown.Add($"Bãi đang còn dưới 15% chỗ trống: +30% = +{Money.Format(lowAvailability)}");
        if (lot.SpotsUnknown) breakdown.Add("Chưa lấy được số chỗ trống: nếu lúc vào bãi còn dưới 15% chỗ thì cộng thêm 30% vé lượt");
        if (longStayBlocks > 0) breakdown.Add($"Gửi quá 24 giờ: {longStayBlocks} × 75.000đ/12 giờ = {Money.Format(longStayBlocks * LongStayBlockPrice)}");
        breakdown.Add("Đây là ước tính theo bảng giá của bãi; phí chính thức tính theo giờ vào/ra thực tế. Vé tháng không bị phụ thu.");

        return new FeeQuote(lot.Id, lot.Name, durationMinutes, basePrice + peak + lowAvailability + longStayBlocks * LongStayBlockPrice, breakdown);
    }

    private static int PeakMinutes(DateTimeOffset start, int from, int to)
    {
        var count = 0;
        for (var m = from; m < to; m++)
        {
            var t = start.AddMinutes(m);
            var weekday = t.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            if (weekday && t.Hour is 7 or 8 or 17 or 18) count++;
        }
        return count;
    }
}
