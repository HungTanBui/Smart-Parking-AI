using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;

namespace SmartParking.Assistant.Application.Common;

public static class GoogleMaps
{
    /// <summary>
    /// Directions link. The user's coordinates are not put in the URL: Google Maps uses the device's current location.
    /// </summary>
    public static string DirectionsUrl(double latitude, double longitude) =>
        string.Create(CultureInfo.InvariantCulture,
            $"https://www.google.com/maps/dir/?api=1&destination={latitude:0.######},{longitude:0.######}&travelmode=driving");

    /// <summary>
    /// Link that starts NAVIGATION right away: on phones it opens the Google Maps app turn-by-turn (dir_action=navigate),
    /// on desktop the directions page. travelmode: driving | two-wheeler | transit | walking.
    /// </summary>
    public static string NavigateUrl(double latitude, double longitude, string travelMode = "driving") =>
        string.Create(CultureInfo.InvariantCulture,
            $"https://www.google.com/maps/dir/?api=1&destination={latitude:0.######},{longitude:0.######}&travelmode={Uri.EscapeDataString(travelMode)}&dir_action=navigate");

    /// <summary>
    /// URL for the route map iframe inside the chat.
    /// - With <paramref name="embedApiKey"/>: the official Google Maps Embed API (free, public key restricted by HTTP referrer).
    /// - Without a key: the legacy keyless embed (output=embed) – fine for dev/demo, Google doesn't guarantee it.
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

            // The Embed API has no motorbike mode → use driving.
            var mode = travelMode is "walking" or "transit" ? travelMode : "driving";
            return $"https://www.google.com/maps/embed/v1/directions?key={key}&origin={origin}&destination={dest}&mode={mode}&language=vi&region=VN";
        }

        if (origin is null)
            return $"https://maps.google.com/maps?q={dest}&hl=vi&z=16&output=embed";

        var flag = travelMode switch { "walking" => "w", "transit" => "r", _ => "d" };
        return $"https://maps.google.com/maps?saddr={origin}&daddr={dest}&dirflg={flag}&hl=vi&output=embed";
    }
}
