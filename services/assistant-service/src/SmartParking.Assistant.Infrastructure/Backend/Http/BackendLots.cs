using System.Collections.Concurrent;
using SmartParking.Assistant.Application.Common;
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

    public int? IdOf(Guid guid) => _ids.TryGetValue(guid, out var id) ? id : null;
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
        $"gửi không quá {p.GraceMinutes} phút miễn phí; {Money.Format(p.FirstBlockPrice)} cho {p.FirstBlockMinutes} phút đầu, " +
        $"sau đó {Money.Format(p.HourlyPrice)} mỗi giờ (chưa đủ giờ tính tròn 1 giờ); vé tháng {Money.Format(p.MonthlyFee)}" +
        (p.MaxDynamicMultiplier > 1 ? $"; giờ đông khách giá có thể tăng tối đa {Surge(p)} lần" : "");

    /// <summary>"1,5" – the Backend's dynamic pricing cap, Vietnamese decimal comma.</summary>
    internal static string Surge(BackendPricing p) => p.MaxDynamicMultiplier.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"));

    private static string OvernightNote(BackendPricing p) =>
        (p.OvernightFee > 0
            ? $"+{Money.Format(p.OvernightFee)} mỗi đêm gửi qua khung {p.OvernightStart}–{p.OvernightEnd}"
            : "không thu thêm phí qua đêm") +
        $"; gửi quá 24 giờ: +{Money.Format(p.ExtendedBlockPrice)} mỗi {p.ExtendedBlockMinutes / 60} giờ";
}

/// <summary>
/// Fee estimate with the rule the Session service charges at exit (SessionFeeCalculator, SRS 3.5.1), so Navi quotes what the
/// user will pay: free up to the grace period; the stay rounded up to the rounding step; the first block; then every started
/// hour at the hourly price up to 24 hours; beyond that one extended block per started block; plus the overnight fee for every
/// overnight window (Vietnam time) the stay touches, even for a minute (SessionFeeCalculator.CountOvernightPeriods, 29/10).
/// shortcut: the Backend has no fee API yet, so the assistant mirrors SessionFeeCalculator; call that API once it exists.
/// </summary>
internal static class LotTariff
{
    private const int HourlyTicketMaxMinutes = 24 * 60;

    public static FeeQuote Calculate(ParkingLotInfo lot, BackendPricing p, DateTimeOffset start, int durationMinutes)
    {
        var breakdown = new List<string>();
        var minutes = Math.Max(1, durationMinutes);
        if (minutes <= p.GraceMinutes)
        {
            breakdown.Add($"Gửi không quá {p.GraceMinutes} phút: miễn phí");
            return new FeeQuote(lot.Id, lot.Name, durationMinutes, 0, breakdown);
        }

        var rounding = p.RoundingMinutes > 0 ? p.RoundingMinutes : 15;
        var rounded = (int)Math.Ceiling(minutes / (double)rounding) * rounding;
        var extraHours = (int)Math.Ceiling((Math.Min(rounded, HourlyTicketMaxMinutes) - p.FirstBlockMinutes) / 60.0);
        extraHours = Math.Max(0, extraHours);
        var hourly = extraHours * p.HourlyPrice;
        breakdown.Add($"{Money.Format(p.FirstBlockPrice)} cho {p.FirstBlockMinutes} phút đầu" +
                      (extraHours > 0 ? $" + {extraHours} giờ tiếp theo × {Money.Format(p.HourlyPrice)} = {Money.Format(hourly)}" : ""));

        var extended = rounded > HourlyTicketMaxMinutes && p.ExtendedBlockMinutes > 0
            ? (int)Math.Ceiling((rounded - HourlyTicketMaxMinutes) / (double)p.ExtendedBlockMinutes) : 0;
        if (extended > 0)
            breakdown.Add($"Gửi quá 24 giờ: {extended} × {Money.Format(p.ExtendedBlockPrice)}/{p.ExtendedBlockMinutes / 60} giờ = {Money.Format(extended * p.ExtendedBlockPrice)}");

        var nights = p.OvernightFee > 0 ? OvernightWindows(start, start.AddMinutes(minutes), p.OvernightStart, p.OvernightEnd) : 0;
        if (nights > 0)
            breakdown.Add($"Phí qua đêm ({p.OvernightStart}–{p.OvernightEnd}): {nights} × {Money.Format(p.OvernightFee)} = {Money.Format(nights * p.OvernightFee)}");
        else if (p.OvernightFee > 0)
            breakdown.Add($"Nếu gửi qua khung {p.OvernightStart}–{p.OvernightEnd} thì cộng thêm {Money.Format(p.OvernightFee)} mỗi đêm");

        breakdown.Add("Đây là ước tính theo bảng giá hiện hành của bãi; phí chính thức tính theo giờ vào/ra thực tế" +
                      (p.MaxDynamicMultiplier > 1 ? $" và có thể tăng tối đa {BackendLotMapper.Surge(p)} lần khi bãi đông." : "."));
        return new FeeQuote(lot.Id, lot.Name, durationMinutes,
            p.FirstBlockPrice + hourly + extended * p.ExtendedBlockPrice + nights * p.OvernightFee, breakdown);
    }

    /// <summary>Overnight windows (Vietnam time) the stay overlaps, the way SessionFeeCalculator.CountOvernightPeriods counts them.</summary>
    internal static int OvernightWindows(DateTimeOffset entry, DateTimeOffset exit, string? from, string? to)
    {
        if (exit <= entry) return 0;
        var start = TimeOnly.TryParse(from, out var s) ? s : new TimeOnly(22, 0);
        var end = TimeOnly.TryParse(to, out var e) ? e : new TimeOnly(6, 0);
        var entryVn = entry.ToOffset(VietnamTime.Offset).DateTime;
        var exitVn = exit.ToOffset(VietnamTime.Offset).DateTime;

        var count = 0;
        for (var day = DateOnly.FromDateTime(entryVn).AddDays(-1); day <= DateOnly.FromDateTime(exitVn); day = day.AddDays(1))
        {
            var windowStart = day.ToDateTime(start);
            var windowEnd = start > end ? day.AddDays(1).ToDateTime(end) : day.ToDateTime(end);
            if ((exitVn < windowEnd ? exitVn : windowEnd) > (entryVn > windowStart ? entryVn : windowStart)) count++;
        }
        return count;
    }
}
