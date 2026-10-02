using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Directions;

/// <summary>
/// Chỉ đường thời gian thực qua SerpApi (engine google_maps_directions).
/// SerpApi chỉ nhận api_key qua query string → client này đã tắt log URL của HttpClient (xem Program.cs)
/// và không bao giờ đưa URL vào log/exception.
/// Riêng tư: toạ độ người dùng chỉ gửi ra bên thứ ba khi người dùng thực sự hỏi đường.
/// </summary>
public sealed partial class SerpApiDirectionsClient(
    HttpClient http,
    IMemoryCache cache,
    IOptions<SerpApiOptions> options,
    ILogger<SerpApiDirectionsClient> logger) : IDirectionsService
{
    private const int MaxRoutes = 3;
    private const int MaxSteps = 6;
    private readonly SerpApiOptions _options = options.Value;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.ApiKey);

    public async Task<DirectionsResult> GetDirectionsAsync(GeoPoint origin, GeoPoint destination, TravelMode mode, CancellationToken ct)
    {
        if (!IsConfigured) throw new DirectionsUnavailableException("SerpApi:ApiKey chưa được cấu hình.");

        // Làm tròn ~100m cho khoá cache: người dùng đứng yên/di chuyển ít vẫn dùng lại kết quả.
        var cacheKey = string.Create(CultureInfo.InvariantCulture,
            $"dir:{origin.Latitude:0.000},{origin.Longitude:0.000}:{destination.Latitude:0.00000},{destination.Longitude:0.00000}:{mode}");
        if (cache.TryGetValue(cacheKey, out DirectionsResult? cached) && cached is not null)
            return cached with { FromCache = true };

        var query = new Dictionary<string, string>
        {
            ["engine"] = "google_maps_directions",
            ["start_coords"] = Coords(origin),
            ["end_coords"] = Coords(destination),
            ["travel_mode"] = mode switch
            {
                TravelMode.TwoWheeler => "9",
                TravelMode.Transit => "3",
                TravelMode.Walking => "2",
                _ => "0"
            },
            ["distance_unit"] = "0",
            ["hl"] = _options.Language,
            ["gl"] = _options.Country,
            ["api_key"] = _options.ApiKey
        };
        var url = "search.json?" + string.Join("&", query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));

        JsonObject root;
        try
        {
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            root = JsonNode.Parse(body) as JsonObject ?? throw new DirectionsUnavailableException("Response SerpApi không hợp lệ.");

            if (!response.IsSuccessStatusCode || root["error"] is not null)
            {
                var error = root["error"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}";
                logger.LogWarning("SerpApi directions lỗi: {Error}", error);
                throw new DirectionsUnavailableException($"Dịch vụ chỉ đường báo lỗi: {error}");
            }
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DirectionsUnavailableException("Dịch vụ chỉ đường phản hồi quá chậm.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DirectionsUnavailableException("Không kết nối được dịch vụ chỉ đường.", ex);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new DirectionsUnavailableException("Response SerpApi không đọc được.", ex);
        }

        var result = Parse(root);
        if (result.Routes.Count == 0)
            throw new DirectionsUnavailableException("Không tìm được tuyến đường phù hợp.");

        cache.Set(cacheKey, result, TimeSpan.FromMinutes(_options.CacheMinutes));
        return result;
    }

    private static DirectionsResult Parse(JsonObject root)
    {
        var routes = new List<RouteInfo>();
        foreach (var direction in (root["directions"] as JsonArray ?? []).OfType<JsonObject>().Take(MaxRoutes))
        {
            var steps = new List<RouteStep>();
            foreach (var trip in (direction["trips"] as JsonArray ?? []).OfType<JsonObject>())
            {
                foreach (var detail in (trip["details"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var title = Clean(Str(detail["title"]));
                    if (title.Length == 0) continue;
                    steps.Add(new RouteStep(title,
                        TravelFormat.Distance(Int(detail["distance"])),
                        TravelFormat.Duration(Int(detail["duration"]))));
                    if (steps.Count >= MaxSteps) break;
                }
                if (steps.Count >= MaxSteps) break;
            }

            routes.Add(new RouteInfo(
                Clean(Str(direction["via"])),
                Int(direction["duration"]),
                Int(direction["distance"]),
                Clean(Str(direction["typical_duration_range"])) is { Length: > 0 } range ? range : null,
                (direction["extensions"] as JsonArray ?? []).Select(e => Clean(Str(e))).Where(e => e.Length > 0).ToList(),
                steps));
        }

        var modes = (root["durations"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(d => new ModeDuration(Str(d["travel_mode"]), Int(d["duration"])))
            .Where(d => d.DurationSeconds > 0)
            .ToList();

        return new DirectionsResult(routes, modes, FromCache: false);
    }



    private static string Coords(GeoPoint p) =>
        string.Create(CultureInfo.InvariantCulture, $"{p.Latitude:0.######},{p.Longitude:0.######}");

    private static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static int Int(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<double>(out var d) ? (int)Math.Round(d) : 0;

    /// <summary>SerpApi trả chuỗi có khoảng trắng kép ("Rẽ  phải  tại  ...").</summary>
    private static string Clean(string text) => MultiSpace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();
}
