using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Application.Common;

/// <summary>Toàn bộ thời gian hiển thị/diễn giải theo giờ Việt Nam (UTC+7, không có DST).</summary>
public static partial class VietnamTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(7);

    private static readonly AsyncLocal<TimeSpan> SkewSlot = new();

    public static DateTimeOffset Now => DateTimeOffset.UtcNow.Add(SkewSlot.Value).ToOffset(Offset);

    /// <summary>Độ lệch so với giờ thật; luôn 0 ngoài <see cref="TravelTo"/>.</summary>
    public static TimeSpan Skew => SkewSlot.Value;

    /// <summary>
    /// CHỈ DÙNG Ở DEVELOPMENT (sinh dữ liệu fine-tune): coi "bây giờ" là <paramref name="now"/> trong luồng async hiện tại,
    /// để kết quả Backend mock khớp với thời điểm ghi trong bối cảnh. Dispose để quay về giờ thật.
    /// </summary>
    public static IDisposable TravelTo(DateTimeOffset now)
    {
        var previous = SkewSlot.Value;
        SkewSlot.Value = now - DateTimeOffset.UtcNow;
        return new SkewScope(previous);
    }

    private sealed class SkewScope(TimeSpan previous) : IDisposable
    {
        public void Dispose() => SkewSlot.Value = previous;
    }

    public static DateTimeOffset ToVietnam(this DateTimeOffset value) => value.ToOffset(Offset);

    public static string Format(DateTimeOffset value) =>
        value.ToOffset(Offset).ToString("HH:mm dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parse thời gian do model sinh ra. Chuỗi không có offset được hiểu là giờ Việt Nam.
    /// </summary>
    public static bool TryParse(string? input, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var text = input.Trim();
        if (ExplicitOffset().IsMatch(text))
        {
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return false;
            value = parsed.ToOffset(Offset);
            return true;
        }

        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return false;
        value = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Offset);
        return true;
    }

    public static string DayOfWeekName(DateTimeOffset value) => value.DayOfWeek switch
    {
        DayOfWeek.Monday => "thứ Hai",
        DayOfWeek.Tuesday => "thứ Ba",
        DayOfWeek.Wednesday => "thứ Tư",
        DayOfWeek.Thursday => "thứ Năm",
        DayOfWeek.Friday => "thứ Sáu",
        DayOfWeek.Saturday => "thứ Bảy",
        _ => "Chủ nhật"
    };

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitOffset();
}
