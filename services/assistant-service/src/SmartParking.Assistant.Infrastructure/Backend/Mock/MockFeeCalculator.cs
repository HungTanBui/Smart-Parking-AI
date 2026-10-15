namespace SmartParking.Assistant.Infrastructure.Backend.Mock;

/// <summary>
/// Simulates the Backend fee rules (SRS 3.5): 15-minute blocks rounded up, first 15 minutes free once a day,
/// fixed overnight fee 22:00–06:00 for walk-in customers. The real Backend is the official fee calculator.
/// </summary>
internal static class MockFeeCalculator
{
    private const int BlockMinutes = 15;

    public static FeeQuote Calculate(MockLot lot, DateTimeOffset start, int durationMinutes, bool isGuest, bool applyGracePeriod)
    {
        start = start.ToVietnam();
        var end = start.AddMinutes(durationMinutes);
        var blockPrice = lot.HourlyRate / (60m / BlockMinutes);

        var chargedBlocks = 0;
        var graceUsed = false;
        var nights = new HashSet<DateOnly>();

        for (var t = start; t < end; t = t.AddMinutes(BlockMinutes))
        {
            if (applyGracePeriod && !graceUsed)
            {
                graceUsed = true;
                continue;
            }

            var isOvernight = t.Hour >= 22 || t.Hour < 6;
            if (isGuest && isOvernight && lot.OvernightRate > 0)
            {
                // A night is identified by the date it starts at 22:00.
                var nightOf = DateOnly.FromDateTime(t.Hour >= 22 ? t.DateTime : t.DateTime.AddDays(-1));
                nights.Add(nightOf);
                continue;
            }

            chargedBlocks++;
        }

        var amount = chargedBlocks * blockPrice + nights.Count * lot.OvernightRate;

        var breakdown = new List<string>();
        if (graceUsed)
            breakdown.Add("Miễn phí 15 phút đầu (áp dụng 1 lần/ngày nếu hôm nay chưa dùng)");
        if (chargedBlocks > 0)
            breakdown.Add($"{chargedBlocks} block 15 phút × {Money.Format(blockPrice)} = {Money.Format(chargedBlocks * blockPrice)} (giá {Money.Format(lot.HourlyRate)}/giờ)");
        if (nights.Count > 0)
            breakdown.Add($"Phí qua đêm 22:00–06:00 × {nights.Count} đêm = {Money.Format(nights.Count * lot.OvernightRate)}");
        breakdown.Add("Đây là ước tính; phí chính thức do hệ thống tính theo giờ vào/ra thực tế (có thể áp dụng giá giờ cao điểm tối đa 150%).");

        return new FeeQuote(lot.Id, lot.Name, durationMinutes, amount, breakdown);
    }
}
