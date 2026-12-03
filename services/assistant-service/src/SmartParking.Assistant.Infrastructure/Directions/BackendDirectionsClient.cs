using System.Net.Http.Json;
using System.Text.Json;
using SmartParking.Assistant.Infrastructure.Backend.Http;

namespace SmartParking.Assistant.Infrastructure.Directions;

/// <summary>
/// Travel time and distance from the Parking service (POST /api/v1/navigation/eta: Goong Maps, or a distance estimate when the
/// Backend has no Goong key). Used in Hybrid mode without a SerpApi key, so "how long to the lot" is answered from team data.
/// One mode per call and no turn-by-turn steps: the ETA API returns neither.
/// </summary>
public sealed class BackendDirectionsClient(IHttpClientFactory http) : IDirectionsService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsConfigured => true;

    public async Task<DirectionsResult> GetDirectionsAsync(GeoPoint origin, GeoPoint destination, TravelMode mode, CancellationToken ct)
    {
        Eta eta;
        try
        {
            using var response = await http.CreateClient(HybridParkingBackendClient.HttpClientName).PostAsJsonAsync("api/v1/navigation/eta", new
            {
                originLatitude = origin.Latitude,
                originLongitude = origin.Longitude,
                destinationLatitude = destination.Latitude,
                destinationLongitude = destination.Longitude,
                mode = ToBackendMode(mode)
            }, Json, ct);
            response.EnsureSuccessStatusCode();
            eta = (await response.Content.ReadFromJsonAsync<Envelope>(Json, ct))?.Data
                  ?? throw new DirectionsUnavailableException("The Backend ETA API returned no data.");
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DirectionsUnavailableException("The Backend ETA API responded too slowly.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DirectionsUnavailableException("Could not get the ETA from the Backend.", ex);
        }
        catch (JsonException ex)
        {
            throw new DirectionsUnavailableException("Could not read the Backend ETA response.", ex);
        }

        var seconds = (eta.DurationInTraffic ?? eta.Duration).Seconds;
        // Via stays empty: the ETA API names no road.
        var route = new RouteInfo("", seconds, eta.Distance.Meters, null,
            eta.IsFallback ? ["Số liệu ước tính theo khoảng cách, không tính kẹt xe."]
            : eta.DurationInTraffic is null ? [] : ["Đã tính theo tình trạng giao thông."], []);
        return new DirectionsResult([route], [], FromCache: false,
            Source: eta.IsFallback ? "ước tính theo khoảng cách (hệ thống Smart Parking), không tính kẹt xe" : "Goong Maps (hệ thống Smart Parking)");
    }

    private static string ToBackendMode(TravelMode mode) => mode switch
    {
        TravelMode.TwoWheeler => "motorcycle",
        TravelMode.Transit => "transit",
        TravelMode.Walking => "walking",
        _ => "driving"
    };

    private sealed record Envelope(Eta? Data);
    private sealed record Eta(EtaDistance Distance, EtaDuration Duration, EtaDuration? DurationInTraffic, bool IsFallback);
    private sealed record EtaDistance(int Meters);
    private sealed record EtaDuration(int Seconds);
}
