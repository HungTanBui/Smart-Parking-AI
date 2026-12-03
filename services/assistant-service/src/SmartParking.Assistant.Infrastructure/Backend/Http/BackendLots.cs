using System.Collections.Concurrent;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.Infrastructure.Backend.Http;

// GET /api/v1/parking-lots and GET /api/v1/parking-lots/{id}/pricing of the Parking service (Sprint 3), only the fields the assistant uses.
internal sealed record BackendPage<T>(List<T> Items, int Page, int TotalPages);

internal sealed record BackendLot(
    Guid Id, string Code, string Name, string Address, string? Description, double Latitude, double Longitude,
    string Status, bool IsActive, bool Is24Hours, string? OpenTime, string? CloseTime, string? ContactPhone,
    bool IsCovered, List<string>? Amenities, List<string>? SupportedVehicleTypes, BackendSlotStats? Slots,
    decimal? HeightLimitMeters = null);

internal sealed record BackendSlotStats(int Total, int Available);

internal sealed record BackendPricing(
    int GraceMinutes, int RoundingMinutes, int FirstBlockMinutes, long FirstBlockPrice, long HourlyPrice,
    int ExtendedBlockMinutes, long ExtendedBlockPrice, long OvernightFee, string OvernightStart, string OvernightEnd, long MonthlyFee,
    decimal MaxDynamicMultiplier = 1m);

// GET /api/v1/parking-lots/{id}/dynamic-pricing (Sprint 4, US-6.2): the multiplier a car entering now gets.
internal sealed record BackendDynamicPricing(bool Active, decimal Multiplier, string? Reason)
{
    public bool Raises => Active && Multiplier > 1;

    /// <summary>"giờ cao điểm", "bãi gần đầy" – why the price is up, in the user's words.</summary>
    public string ReasonText => Reason switch
    {
        "PeakHour" => "giờ cao điểm",
        "HighOccupancy" => "bãi gần đầy",
        "PeakHourAndHighOccupancy" => "giờ cao điểm, bãi gần đầy",
        _ => "bãi đông khách"
    };
}

// GET /api/v1/sessions/fee-estimate (Sprint 4): the Session service's own calculator at the normal price (multiplier 1).
// Since BE 20–25/11 FeeVnd includes the peak-hour surcharge, itemised in PeakLines (one per peak window the stay touches).
internal sealed record BackendFeeEstimate(long FeeVnd, BackendFeeBreakdown Breakdown, BackendFeePricing Pricing,
    IReadOnlyList<BackendPeakLine>? PeakLines = null);

internal sealed record BackendFeeBreakdown(
    bool GraceApplied, long FirstBlockFeeVnd, long ExtraHours, long HourlyFeeVnd, long ExtendedBlocks, long ExtendedFeeVnd,
    long BaseFeeVnd, int OvernightPeriods, long OvernightFeeVnd, long PeakSurchargeVnd = 0, int PeakMinutes = 0);

// Same JSON shape in Booking and Session (PeakLineDto): Label is already Vietnamese, e.g. "Giờ cao điểm 17:00–19:00 (T2 23/11)".
internal sealed record BackendPeakLine(string Label, int Minutes, decimal Multiplier, long Amount);

// GET /api/v1/reservations/quote: what Booking will charge for the reservation, peak surcharge included.
internal sealed record BackendReservationQuote(long TotalAmount, long BaseAmount = 0, long PeakSurcharge = 0, long OvernightAmount = 0,
    int PeakMinutes = 0, int OvernightPeriods = 0, IReadOnlyList<BackendPeakLine>? PeakLines = null);

internal sealed record BackendFeePricing(
    bool HasTariff, int GraceMinutes, int FirstBlockMinutes, long FirstBlockPriceVnd, long HourlyPriceVnd, int ExtendedBlockMinutes,
    long ExtendedBlockPriceVnd, long OvernightFeeVnd, string OvernightStart, string OvernightEnd, decimal MaxDynamicMultiplier);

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
        (int Total, int Free)? chargingSlots = null, BackendDynamicPricing? dynamic = null)
    {
        var amenities = lot.Amenities ?? [];
        var hours = lot.Is24Hours || lot.OpenTime is null || lot.CloseTime is null ? "24/7" : $"{lot.OpenTime}–{lot.CloseTime}";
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
            HasElevator: amenities.Contains("Elevator"))   // what the lot lists, never assumed for a known lot
        {
            SpotsUnknown = lot.Slots is not { Total: > 0 },   // a lot created without its slot layout yet has nothing to count
            HeightLimitMeters = lot.HeightLimitMeters is > 0 ? lot.HeightLimitMeters : null,
            OperatingHoursKnown = lot.Is24Hours || (TimeOnly.TryParse(lot.OpenTime, out _) && TimeOnly.TryParse(lot.CloseTime, out _)),
            PriceNote = pricing is null ? "chưa có bảng giá" : PriceNote(pricing, dynamic),
            // No tariff: say so, or the lot view reads HourlyRate 0 as "free overnight" (live test 22/10/2026, lot B)
            OvernightNote = pricing is null ? "chưa có bảng giá" : OvernightNote(pricing),
            // Lot staff write the description and every driver asking about the lot reads it through the model
            Rules = UntrustedText.Clean(lot.Description, 400) is { Length: > 0 } rules ? rules : null,
            VehicleTypes = (lot.SupportedVehicleTypes ?? []).Select(VehicleCategories.FromVehicleType).Distinct().DefaultIfEmpty(VehicleCategories.Car).ToList(),
            Area = Area(lot.Address),
            Phone = lot.ContactPhone,   // only what the lot published: no built-in contact (real data only, Khôi 28/11)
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

    private static string PriceNote(BackendPricing p, BackendDynamicPricing? dynamic) =>
        $"gửi không quá {p.GraceMinutes} phút miễn phí; {Money.Format(p.FirstBlockPrice)} cho {p.FirstBlockMinutes} phút đầu, " +
        $"sau đó {Money.Format(p.HourlyPrice)} mỗi giờ (chưa đủ giờ tính tròn 1 giờ); vé tháng {Money.Format(p.MonthlyFee)}" +
        (dynamic is { Raises: true } d
            ? $"; hiện bãi đang tăng giá {Factor(d.Multiplier)} lần ({d.ReasonText}): tiền gửi theo giờ nhân {Factor(d.Multiplier)}, " +
              "phí qua đêm không đổi; giá tạm tính, chốt khi thanh toán"
            : p.MaxDynamicMultiplier > 1 ? $"; giờ đông khách giá có thể tăng tối đa {Surge(p)} lần" : "");

    /// <summary>"1,5" – the Backend's dynamic pricing cap, Vietnamese decimal comma.</summary>
    internal static string Surge(BackendPricing p) => Factor(p.MaxDynamicMultiplier);

    internal static string Factor(decimal multiplier) => multiplier.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"));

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
/// <see cref="FromEstimate"/> words the Session service's own estimate (GET /api/v1/sessions/fee-estimate); <see cref="Calculate"/>
/// is the fallback when that API fails, so its quote says it is Navi's own estimate.
/// </summary>
internal static class LotTariff
{
    private const int HourlyTicketMaxMinutes = 24 * 60;

    /// <summary>
    /// What the Parking service charges for a reservation (ReservationFeeCalculator, not the Session one): no grace period, no
    /// dynamic multiplier, a price of 0 means its default. The draft must show exactly what the user is asked to pay.
    /// </summary>
    public static FeeQuote ReservationFee(ParkingLotInfo lot, BackendPricing p, DateTimeOffset start, int durationMinutes)
    {
        var terms = p with
        {
            GraceMinutes = 0,
            FirstBlockMinutes = p.FirstBlockMinutes > 0 ? p.FirstBlockMinutes : 90,
            FirstBlockPrice = p.FirstBlockPrice > 0 ? p.FirstBlockPrice : 30_000,
            HourlyPrice = p.HourlyPrice > 0 ? p.HourlyPrice : 10_000,
            ExtendedBlockMinutes = p.ExtendedBlockMinutes > 0 ? p.ExtendedBlockMinutes : 720,
            ExtendedBlockPrice = p.ExtendedBlockPrice > 0 ? p.ExtendedBlockPrice : 75_000,
            OvernightFee = p.OvernightFee >= 0 ? p.OvernightFee : 50_000
        };
        var quote = Calculate(lot, terms, start, durationMinutes);
        return quote with
        {
            Breakdown = [.. quote.Breakdown.Take(quote.Breakdown.Count - 1),
                "Đây là số tiền đặt chỗ hệ thống sẽ thu, theo bảng giá hiện hành của bãi (đặt trước không áp hệ số giá động)."]
        };
    }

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

        breakdown.Add("Hệ thống tính phí chưa phản hồi nên đây là ước tính của Navi theo bảng giá hiện hành; giá tạm tính, chốt khi thanh toán" +
                      (p.MaxDynamicMultiplier > 1 ? $" và có thể tăng tối đa {BackendLotMapper.Surge(p)} lần khi bãi đông." : "."));
        return new FeeQuote(lot.Id, lot.Name, durationMinutes,
            p.FirstBlockPrice + hourly + extended * p.ExtendedBlockPrice + nights * p.OvernightFee, breakdown);
    }

    /// <summary>
    /// The Session service's estimate in words. <paramref name="surge"/> is the multiplier in force now, given only for a stay that
    /// starts now: the API quotes the normal price, and the Backend scales the time-based part (not the overnight fee) at check-in,
    /// rounded up to 1.000đ (SessionFeeCalculator.ApplyDynamicMultiplier).
    /// </summary>
    public static FeeQuote FromEstimate(ParkingLotInfo lot, BackendFeeEstimate e, int durationMinutes, BackendDynamicPricing? surge)
    {
        var (b, p) = (e.Breakdown, e.Pricing);
        var breakdown = new List<string>();
        if (b.GraceApplied)
        {
            breakdown.Add($"Gửi không quá {p.GraceMinutes} phút: miễn phí");
            return new FeeQuote(lot.Id, lot.Name, durationMinutes, e.FeeVnd, breakdown);
        }

        breakdown.Add($"{Money.Format(b.FirstBlockFeeVnd)} cho {p.FirstBlockMinutes} phút đầu" +
                      (b.ExtraHours > 0 ? $" + {b.ExtraHours} giờ tiếp theo × {Money.Format(p.HourlyPriceVnd)} = {Money.Format(b.HourlyFeeVnd)}" : ""));
        if (b.ExtendedBlocks > 0)
            breakdown.Add($"Gửi quá 24 giờ: {b.ExtendedBlocks} × {Money.Format(p.ExtendedBlockPriceVnd)}/{p.ExtendedBlockMinutes / 60} giờ = {Money.Format(b.ExtendedFeeVnd)}");

        // Always the Backend's total: it already holds the peak surcharge, so scaling it again by the live multiplier counted it twice.
        breakdown.AddRange(PeakLines(e.PeakLines, b.PeakSurchargeVnd, b.PeakMinutes));
        if (surge is { Raises: true } s)
            breakdown.Add($"Lúc này bãi đang đông ({s.ReasonText}).");

        if (b.OvernightPeriods > 0)
            breakdown.Add($"Phí qua đêm ({p.OvernightStart}–{p.OvernightEnd}): {b.OvernightPeriods} × {Money.Format(p.OvernightFeeVnd)} = {Money.Format(b.OvernightFeeVnd)}");
        else if (p.OvernightFeeVnd > 0)
            breakdown.Add($"Nếu gửi qua khung {p.OvernightStart}–{p.OvernightEnd} thì cộng thêm {Money.Format(p.OvernightFeeVnd)} mỗi đêm");

        breakdown.Add("Giá tạm tính, chốt khi thanh toán theo giờ vào/ra thực tế" +
                      (surge is not { Raises: true } && p.MaxDynamicMultiplier > 1
                          ? $"; giờ đông khách giá có thể tăng tối đa {BackendLotMapper.Factor(p.MaxDynamicMultiplier)} lần." : "."));
        return new FeeQuote(lot.Id, lot.Name, durationMinutes, e.FeeVnd, breakdown);
    }

    /// <summary>One line per peak window; a bare total when the Backend sent no lines.</summary>
    internal static IEnumerable<string> PeakLines(IReadOnlyList<BackendPeakLine>? lines, long surcharge, int minutes) =>
        lines is { Count: > 0 }
            ? lines.Where(l => l.Amount > 0).Select(l => $"Phụ phí {LowerFirst(l.Label)} ({l.Minutes} phút, hệ số {BackendLotMapper.Factor(l.Multiplier)}): +{Money.Format(l.Amount)}")
            : surcharge > 0 ? [$"Phụ phí giờ cao điểm ({minutes} phút): +{Money.Format(surcharge)}"] : [];

    private static string LowerFirst(string s) => s.Length > 0 ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    /// <summary>The reservation price Booking quoted, in words.</summary>
    public static FeeQuote FromReservationQuote(ParkingLotInfo lot, BackendReservationQuote q, BackendPricing p, int durationMinutes)
    {
        var breakdown = new List<string> { $"Tiền gửi theo bảng giá: {Money.Format(q.BaseAmount)}" };
        breakdown.AddRange(PeakLines(q.PeakLines, q.PeakSurcharge, q.PeakMinutes));
        if (q.OvernightPeriods > 0)
            breakdown.Add($"Phí qua đêm ({p.OvernightStart}–{p.OvernightEnd}): {q.OvernightPeriods} đêm = {Money.Format(q.OvernightAmount)}");
        breakdown.Add("Đây là số tiền đặt chỗ hệ thống sẽ thu (đã gồm phụ phí giờ cao điểm nếu có).");
        return new FeeQuote(lot.Id, lot.Name, durationMinutes, q.TotalAmount, breakdown);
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
