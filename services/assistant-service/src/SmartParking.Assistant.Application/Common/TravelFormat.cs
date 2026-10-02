using System.Globalization;

namespace SmartParking.Assistant.Application.Common;

/// <summary>Thời gian / quãng đường đọc được bằng tiếng Việt (dùng cho cả text và giọng nói).</summary>
public static class TravelFormat
{
    public static string Duration(int seconds)
    {
        if (seconds <= 0) return "";
        if (seconds < 60) return $"{seconds} giây";
        var minutes = (int)Math.Round(seconds / 60.0);
        return minutes < 60 ? $"{minutes} phút" : $"{minutes / 60} giờ {minutes % 60} phút";
    }

    public static string Distance(int meters)
    {
        if (meters <= 0) return "";
        return meters < 1000
            ? $"{meters} m"
            : (meters / 1000.0).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " km";
    }
}
