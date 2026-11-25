namespace SmartParking.Assistant.Infrastructure.Directions;

/// <summary>
/// Offline route estimate for demo/eval environments without SerpApi:ApiKey (enabled by MockData:EstimateDirections).
/// Great-circle distance × a street factor at average city speeds – enough to give the model real figures instead of made-up ones.
/// v6 eval on Kaggle (12/10/2026): no key → get_directions hidden → 4/4 "how far" cases failed although the model was fine.
/// </summary>
public sealed class EstimatedDirectionsClient : IDirectionsService
{
    private const double RoadFactor = 1.3;

    private static readonly Dictionary<TravelMode, double> SpeedKmh = new()
    {
        [TravelMode.Driving] = 20, [TravelMode.TwoWheeler] = 22, [TravelMode.Transit] = 12, [TravelMode.Walking] = 4.5
    };

    public bool IsConfigured => true;

    public Task<DirectionsResult> GetDirectionsAsync(GeoPoint origin, GeoPoint destination, TravelMode mode, CancellationToken ct)
    {
        var km = GeoMath.DistanceKm(origin.Latitude, origin.Longitude, destination.Latitude, destination.Longitude) * RoadFactor;
        int Seconds(TravelMode m) => (int)Math.Round(km / SpeedKmh[m] * 3600);

        var route = new RouteInfo("ước tính theo khoảng cách (demo, không tính kẹt xe)", Seconds(mode), (int)Math.Round(km * 1000),
            null, ["Số liệu ước tính – chưa kết nối dịch vụ bản đồ thời gian thực."], []);
        var others = SpeedKmh.Keys.Where(m => m != mode).Select(m => new ModeDuration(m.ToString(), Seconds(m))).ToList();
        return Task.FromResult(new DirectionsResult([route], others, FromCache: false, Source: "ước tính theo khoảng cách (demo), không tính kẹt xe"));
    }
}
