using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Directions;

/// <summary>
/// Real-time directions via SerpApi (google_maps_directions engine).
/// SerpApi only takes api_key in the query string → this client has HttpClient URL logging turned off (see Program.cs)
/// and never puts the URL in a log/exception.
/// Privacy: the user's coordinates go to a third party only when the user actually asks for directions.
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

    /// <summary>Gets cached or live routes, translating service failures into directions unavailable errors.</summary>
    /// <param name="origin">The route's starting coordinates.</param>
    /// <param name="destination">The route's destination coordinates.</param>
    /// <param name="mode">The requested travel mode.</param>
    /// <param name="ct">The token that cancels the request; caller cancellation is propagated.</param>
    /// <returns>The routes and travel mode durations, marked when served from cache.</returns>
    public async Task<DirectionsResult> GetDirectionsAsync(GeoPoint origin, GeoPoint destination, TravelMode mode, CancellationToken ct)
    {
        if (!IsConfigured) throw new DirectionsUnavailableException("SerpApi:ApiKey is not configured.");

        // Round to ~100m for the cache key: a user standing still/moving a little reuses the result.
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
            if (!response.IsSuccessStatusCode)
            {
                // Keep a textual API error when available; a malformed error body must not hide the HTTP status.
                try { root = JsonNode.Parse(body) as JsonObject ?? new JsonObject(); }
                catch (System.Text.Json.JsonException) { root = new JsonObject(); }
            }
            else
                root = JsonNode.Parse(body) as JsonObject ?? throw new DirectionsUnavailableException("Invalid SerpApi response.");

            if (!response.IsSuccessStatusCode || root["error"] is not null)
            {
                var error = root["error"] is JsonValue value && value.TryGetValue<string>(out var detail)
                    ? detail : $"HTTP {(int)response.StatusCode}";
                logger.LogWarning("SerpApi directions error: {Error}", error);
                throw new DirectionsUnavailableException($"The directions service returned an error: {error}");
            }
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DirectionsUnavailableException("The directions service responded too slowly.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DirectionsUnavailableException("Could not reach the directions service.", ex);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new DirectionsUnavailableException("Could not read the SerpApi response.", ex);
        }

        var result = Parse(root);
        if (result.Routes.Count == 0)
            throw new DirectionsUnavailableException("No suitable route found.");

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

    /// <summary>SerpApi returns strings with double spaces ("Rẽ  phải  tại  ...").</summary>
    private static string Clean(string text) => MultiSpace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();
}
