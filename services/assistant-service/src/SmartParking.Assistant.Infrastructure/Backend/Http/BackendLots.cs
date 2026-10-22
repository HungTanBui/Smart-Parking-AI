using System.Collections.Concurrent;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.Infrastructure.Backend.Http;

// GET /api/v1/parking-lots and GET /api/v1/parking-lots/{id}/pricing of the Parking service (Sprint 3), only the fields the assistant uses.
internal sealed record BackendPage<T>(List<T> Items, int Page, int TotalPages);

internal sealed record BackendLot(
    Guid Id, string Code, string Name, string Address, string? Description, double Latitude, double Longitude,
    string Status, bool IsActive, bool Is24Hours, string? OpenTime, string? CloseTime, string? ContactPhone,
    bool IsCovered, List<string>? Amenities, List<string>? SupportedVehicleTypes, BackendSlotStats? Slots);

internal sealed record BackendSlotStats(int Total, int Available);

internal sealed record BackendPricing(
    int GraceMinutes, int RoundingMinutes, int FirstBlockMinutes, long FirstBlockPrice, long HourlyPrice,
    int ExtendedBlockMinutes, long ExtendedBlockPrice, long OvernightFee, string OvernightStart, string OvernightEnd, long MonthlyFee,
    decimal MaxDynamicMultiplier = 1m);

/// <summary>
/// The Backend's lots keep Guid ids; the model was trained on small integer lot_id values, so each Guid gets a number
/// for the life of the process. Bãi xe Nguyễn Huệ keeps 100000, the id it had before the lot API existed.
/// </summary>
internal sealed class LotIds
{
    private readonly ConcurrentDictionary<Guid, int> _ids = new();
    private readonly ConcurrentDictionary<int, Guid> _guids = new();
    private int _next = NguyenHueLot.Id;

    public int For(BackendLot lot) => _ids.GetOrAdd(lot.Id, guid =>
    {
        var id = lot.Code == NguyenHueLot.Code ? NguyenHueLot.Id : Interlocked.Increment(ref _next);
        _guids[id] = guid;
        return id;
    });

    public Guid? GuidOf(int id) => _guids.TryGetValue(id, out var guid) ? guid : null;
}

internal static class BackendLotMapper
{
    public static ParkingLotInfo ToLotInfo(BackendLot lot, int id, BackendPricing? pricing, IReadOnlyList<FloorAvailability> floors, DateTimeOffset now,
        (int Total, int Free)? chargingSlots = null)
    {
        var amenities = lot.Amenities ?? [];
        var hours = lot.Is24Hours || lot.OpenTime is null || lot.CloseTime is null ? "24/7" : $"{lot.OpenTime}–{lot.CloseTime}";
        var isNguyenHue = lot.Code == NguyenHueLot.Code;
        return new ParkingLotInfo(
            id, lot.Code, lot.Name, lot.Address, lot.Latitude, lot.Longitude,
            lot.Slots?.Total ?? 0, lot.Slots?.Available ?? 0,
            // Only for "max price per hour" filters and sorting: the first block expressed per hour; PriceNote is what users see.
            HourlyRate: pricing is null || pricing.FirstBlockMinutes <= 0 ? 0 : pricing.FirstBlockPrice * 60m / pricing.FirstBlockMinutes,
            OvernightRate: pricing?.OvernightFee ?? 0,
            OperatingHours: hours,
            IsOpenNow: lot.IsActive && lot.Status == "Open" && IsWithinHours(lot, now),
            HasEvCharging: amenities.Contains("EvCharging") || chargingSlots is { Total: > 0 },
            HasCoveredRoof: lot.IsCovered,
            HasElevator: isNguyenHue)
        {
            SpotsUnknown = lot.Slots is not { Total: > 0 },   // a lot created without its slot layout yet has nothing to count
            PriceNote = pricing is null ? "chưa có bảng giá" : PriceNote(pricing),
            // No tariff: say so, or the lot view reads HourlyRate 0 as "free overnight" (live test 22/10/2026, lot B)
            OvernightNote = pricing is null ? "chưa có bảng giá" : OvernightNote(pricing),
            Rules = isNguyenHue ? NguyenHueLot.HouseRules : lot.Description,
            VehicleTypes = (lot.SupportedVehicleTypes ?? []).Select(VehicleCategories.FromVehicleType).Distinct().DefaultIfEmpty(VehicleCategories.Car).ToList(),
            Area = Area(lot.Address),
            Phone = lot.ContactPhone ?? (isNguyenHue ? NguyenHueLot.Phone : null),
            Floors = floors,
            FreeChargingSlots = chargingSlots is { Total: > 0 } c ? c.Free : null
        };
    }

    /// <summary>"68A Nguyễn Huệ, Phường Bến Nghé, Quận 1, TP. Hồ Chí Minh" → "TP. Hồ Chí Minh – Quận 1" (city – district, for area search).</summary>
    internal static string? Area(string address)
    {
        var parts = address.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? $"{parts[^1]} – {parts[^2]}" : null;
    }

    private static bool IsWithinHours(BackendLot lot, DateTimeOffset now)
    {
        if (lot.Is24Hours || !TimeOnly.TryParse(lot.OpenTime, out var open) || !TimeOnly.TryParse(lot.CloseTime, out var close)) return true;
        var t = TimeOnly.FromDateTime(now.ToVietnam().DateTime);
        return open <= close ? t >= open && t < close : t >= open || t < close;   // close after midnight
    }

    private static string PriceNote(BackendPricing p) =>
        $"dưới {p.GraceMinutes} phút miễn phí; {Money.Format(p.FirstBlockPrice)} cho {p.FirstBlockMinutes} phút đầu, " +
        $"sau đó {Money.Format(p.HourlyPrice)}/giờ (tính theo từng {p.RoundingMinutes} phút); vé tháng {Money.Format(p.MonthlyFee)}" +
        (p.MaxDynamicMultiplier > 1 ? $"; giờ đông khách giá có thể tăng tối đa {Surge(p)} lần" : "");

    /// <summary>"1,5" – the Backend's dynamic pricing cap, Vietnamese decimal comma.</summary>
    internal static string Surge(BackendPricing p) => p.MaxDynamicMultiplier.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"));

    private static string OvernightNote(BackendPricing p) =>
        $"qua đêm {p.OvernightStart}–{p.OvernightEnd}: +{Money.Format(p.OvernightFee)}; " +
        $"gửi quá 24 giờ: +{Money.Format(p.ExtendedBlockPrice)} mỗi {p.ExtendedBlockMinutes / 60} giờ";
}

/// <summary>
/// Fee estimate from the lot's Backend tariff (SRS 3.5.1, as the admin pricing page describes it): free under the grace period,
/// the first block, then the hourly price per rounding step for the rest of the first 24 hours, one extended block per started
/// block beyond 24 hours, and the overnight fee once per night the stay reaches into.
/// shortcut: the Backend has no fee API yet, so the assistant computes it; call that API once the Backend has one.
/// </summary>
internal static class LotTariff
{
    private const int HourlyTicketMaxMinutes = 24 * 60;

    public static FeeQuote Calculate(ParkingLotInfo lot, BackendPricing p, DateTimeOffset start, int durationMinutes)
    {
        var breakdown = new List<string>();
        if (durationMinutes < p.GraceMinutes)
        {
            breakdown.Add($"Dưới {p.GraceMinutes} phút: miễn phí");
            return new FeeQuote(lot.Id, lot.Name, durationMinutes, 0, breakdown);
        }

        var hourlyMinutes = Math.Min(durationMinutes, HourlyTicketMaxMinutes);
        var steps = p.RoundingMinutes <= 0 ? 0 : (int)Math.Ceiling(Math.Max(0, hourlyMinutes - p.FirstBlockMinutes) / (double)p.RoundingMinutes);
        var hourly = Math.Round(steps * p.RoundingMinutes * p.HourlyPrice / 60m, MidpointRounding.AwayFromZero);   // whole VND
        breakdown.Add($"{Money.Format(p.FirstBlockPrice)} cho {p.FirstBlockMinutes} phút đầu" +
                      (steps > 0 ? $" + {steps * p.RoundingMinutes} phút tiếp theo × {Money.Format(p.HourlyPrice)}/giờ = {Money.Format(hourly)}" : ""));

        var extended = durationMinutes > HourlyTicketMaxMinutes && p.ExtendedBlockMinutes > 0
            ? (int)Math.Ceiling((durationMinutes - HourlyTicketMaxMinutes) / (double)p.ExtendedBlockMinutes) : 0;
        if (extended > 0)
            breakdown.Add($"Gửi quá 24 giờ: {extended} × {Money.Format(p.ExtendedBlockPrice)}/{p.ExtendedBlockMinutes / 60} giờ = {Money.Format(extended * p.ExtendedBlockPrice)}");

        var nights = Nights(start, durationMinutes, p);
        if (nights > 0)
            breakdown.Add($"Qua đêm ({p.OvernightStart}–{p.OvernightEnd}): {nights} × {Money.Format(p.OvernightFee)}");

        breakdown.Add("Đây là ước tính theo bảng giá hiện hành của bãi; phí chính thức tính theo giờ vào/ra thực tế" +
                      (p.MaxDynamicMultiplier > 1 ? $" và có thể tăng tối đa {BackendLotMapper.Surge(p)} lần khi bãi đông." : "."));
        return new FeeQuote(lot.Id, lot.Name, durationMinutes,
            p.FirstBlockPrice + hourly + extended * p.ExtendedBlockPrice + nights * p.OvernightFee, breakdown);
    }

    /// <summary>Overnight windows (e.g. 22:00–06:00, Vietnam time) the stay reaches into.</summary>
    private static int Nights(DateTimeOffset start, int durationMinutes, BackendPricing p)
    {
        if (p.OvernightFee <= 0 || !TimeOnly.TryParse(p.OvernightStart, out var from) || !TimeOnly.TryParse(p.OvernightEnd, out var to)) return 0;
        var begin = start.ToVietnam();
        var end = begin.AddMinutes(durationMinutes);
        var nights = 0;
        for (var day = begin.Date.AddDays(-1); day <= end.Date; day = day.AddDays(1))
        {
            var windowStart = new DateTimeOffset(day + from.ToTimeSpan(), begin.Offset);
            var windowEnd = new DateTimeOffset(day.AddDays(to <= from ? 1 : 0) + to.ToTimeSpan(), begin.Offset);
            if (begin < windowEnd && end > windowStart) nights++;
        }
        return nights;
    }
}
