using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Application.Common;

public static class GoogleMaps
{
    /// <summary>
    /// Link chỉ đường. Không gắn toạ độ người dùng vào URL: Google Maps tự lấy vị trí hiện tại của thiết bị.
    /// </summary>
    public static string DirectionsUrl(double latitude, double longitude) =>
        string.Create(CultureInfo.InvariantCulture,
            $"https://www.google.com/maps/dir/?api=1&destination={latitude:0.######},{longitude:0.######}&travelmode=driving");

    /// <summary>
    /// Link bắt đầu DẪN ĐƯỜNG ngay: trên điện thoại mở app Google Maps ở chế độ turn-by-turn (dir_action=navigate),
    /// trên máy tính mở trang chỉ đường. travelmode: driving | two-wheeler | transit | walking.
    /// </summary>
    public static string NavigateUrl(double latitude, double longitude, string travelMode = "driving") =>
        string.Create(CultureInfo.InvariantCulture,
            $"https://www.google.com/maps/dir/?api=1&destination={latitude:0.######},{longitude:0.######}&travelmode={Uri.EscapeDataString(travelMode)}&dir_action=navigate");

    /// <summary>
    /// URL cho iframe bản đồ tuyến đường trong khung chat.
    /// - Có <paramref name="embedApiKey"/>: Google Maps Embed API chính thức (miễn phí, key public giới hạn theo HTTP referrer).
    /// - Không có key: dạng nhúng cũ không cần key (output=embed) – đủ cho dev/demo, Google không cam kết duy trì.
    /// </summary>
    public static string EmbedUrl(double? originLat, double? originLng, double destLat, double destLng, string travelMode, string? embedApiKey)
    {
        var ci = CultureInfo.InvariantCulture;
        var dest = string.Create(ci, $"{destLat:0.######},{destLng:0.######}");
        var origin = originLat is { } oLat && originLng is { } oLng ? string.Create(ci, $"{oLat:0.######},{oLng:0.######}") : null;

        if (!string.IsNullOrWhiteSpace(embedApiKey))
        {
            var key = Uri.EscapeDataString(embedApiKey);
            if (origin is null)
                return $"https://www.google.com/maps/embed/v1/place?key={key}&q={dest}&language=vi&region=VN";

            // Embed API không có chế độ xe máy → dùng driving.
            var mode = travelMode is "walking" or "transit" ? travelMode : "driving";
            return $"https://www.google.com/maps/embed/v1/directions?key={key}&origin={origin}&destination={dest}&mode={mode}&language=vi&region=VN";
        }

        if (origin is null)
            return $"https://maps.google.com/maps?q={dest}&hl=vi&z=16&output=embed";

        var flag = travelMode switch { "walking" => "w", "transit" => "r", _ => "d" };
        return $"https://maps.google.com/maps?saddr={origin}&daddr={dest}&dirflg={flag}&hl=vi&output=embed";
    }
}
