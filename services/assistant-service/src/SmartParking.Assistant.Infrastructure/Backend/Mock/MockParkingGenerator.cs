using System.Text.Json;

namespace SmartParking.Assistant.Infrastructure.Backend.Mock;

/// <summary>Catalogue of REAL places (Google Maps) – see Backend/Mock/Data/real-parking-places.json.</summary>
internal sealed record PlaceCatalog(IReadOnlyList<CatalogCampus> Campuses, IReadOnlyList<CatalogPlace> Places, IReadOnlyList<CatalogArea>? Areas = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static PlaceCatalog? Load(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<PlaceCatalog>(stream, JsonOptions);
    }
}

internal sealed record CatalogCampus(string Code, string City, string Name, string Address, double Latitude, double Longitude);

/// <summary>Areas scanned on Google Maps (centre + radius kept) – see tools/mockdata/fetch_real_places.py.</summary>
internal sealed record CatalogArea(string Code, string City, string CityName, string Name, double Latitude, double Longitude, double RadiusKm);

internal sealed record CatalogHours(bool Open24h, string? Opens, string? Closes);

/// <param name="Area">Area code, e.g. "hcm-q1", "hanoi-caugiay".</param>
/// <param name="City">City code, e.g. "hcm", "hanoi", "danang".</param>
internal sealed record CatalogPlace(
    string Area,
    string City,
    string AreaName,
    string Name,
    string? Address,
    double Latitude,
    double Longitude,
    string? Phone,
    double? Rating,
    int Reviews,
    string? GoogleType,
    CatalogHours? Hours,
    bool MotorbikeOnly,
    bool Free);

/// <summary>
/// Generates mock lots from real places: keeps name/address/coordinates/phone/rating/hours (when Google has them),
/// while capacity, free spots, price, vehicle types, amenities and hours (when Google lacks them) come from the given <see cref="Random"/>
/// → the same seed gives the same data set.
/// </summary>
internal static class MockParkingGenerator
{
    /// <summary>Hourly car price (VND) per city – big cities cost more.</summary>
    private static readonly Dictionary<string, (int Min, int Max)> CarRateByCity = new()
    {
        ["hcm"] = (15000, 30000),
        ["hanoi"] = (15000, 30000),
        ["danang"] = (10000, 25000),
        ["haiphong"] = (10000, 25000),
        ["nhatrang"] = (10000, 25000),
        ["vungtau"] = (10000, 25000),
        ["dalat"] = (10000, 25000),
        ["cantho"] = (10000, 20000),
        ["quynhon"] = (10000, 20000),
        ["hue"] = (10000, 20000)
    };

    private static readonly Dictionary<string, string> CampusAreaName = new()
    {
        ["hcm"] = "TP.HCM – Thủ Đức (gần ĐH FPT)",
        ["hanoi"] = "Hà Nội – Hòa Lạc (gần ĐH FPT)",
        ["danang"] = "Đà Nẵng – Ngũ Hành Sơn (gần ĐH FPT)",
        ["cantho"] = "Cần Thơ – Ninh Kiều (gần ĐH FPT)",
        ["quynhon"] = "Quy Nhơn – Khu đô thị mới (gần ĐH FPT)"
    };

    public static List<MockLot> Generate(PlaceCatalog catalog, Random rng, int firstId, bool includePlaces, bool includeCampuses)
    {
        var lots = new List<MockLot>();
        var id = firstId;

        if (includeCampuses)
        {
            foreach (var campus in catalog.Campuses)
                lots.Add(CampusLot(campus, id++, rng));
        }

        if (includePlaces)
        {
            foreach (var place in catalog.Places)
                lots.Add(PlaceLot(place, id++, rng));
        }

        return lots;
    }

    private static MockLot CampusLot(CatalogCampus campus, int id, Random rng)
    {
        var capacity = RoundTo(rng.Next(200, 601), 10);
        var available = RandomAvailability(capacity, rng);
        return new MockLot
        {
            Id = id,
            Code = $"LOT-FPT-{campus.Code.ToUpperInvariant()}",
            Name = $"Bãi đỗ xe {campus.Name}",
            Address = campus.Address,
            Area = CampusAreaName.GetValueOrDefault(campus.Code, campus.City),
            Latitude = campus.Latitude,
            Longitude = campus.Longitude,
            TotalCapacity = capacity,
            AvailableSpots = available,
            HourlyRate = RoundTo(rng.Next(5000, 15001), 5000),
            OvernightRate = 0,
            Opens = new TimeOnly(6, 0),
            Closes = new TimeOnly(22, 0),
            VehicleTypes = [VehicleCategories.Car, VehicleCategories.Motorbike],
            HasEvCharging = rng.NextDouble() < 0.5,
            HasCoveredRoof = true,
            HasElevator = false,
            FreeSlotCodes = Slots($"FPT{id}-", Math.Min(available, 20))
        };
    }

    private static MockLot PlaceLot(CatalogPlace place, int id, Random rng)
    {
        var isGarage = place.GoogleType is "Gara đỗ xe" or "Kho giữ xe ô tô" or "Dịch vụ đỗ xe có người phục vụ";
        var isTruckLot = place.GoogleType == "Bãi đỗ xe tải";
        var capacity = place.MotorbikeOnly ? RoundTo(rng.Next(100, 501), 10)
            : place.GoogleType == "Khu đậu xe công cộng" ? RoundTo(rng.Next(80, 301), 10)
            : isGarage ? RoundTo(rng.Next(20, 151), 5)
            : RoundTo(rng.Next(20, 201), 5);
        var available = RandomAvailability(capacity, rng);

        // Hours: real hours when Google has them; random otherwise.
        TimeOnly? opens = null, closes = null;
        if (place.Hours is { Open24h: false, Opens: { } o, Closes: { } c })
        {
            opens = TimeOnly.Parse(o);
            closes = TimeOnly.Parse(c);
        }
        else if (place.Hours is null)
        {
            var roll = rng.NextDouble();
            if (roll >= 0.5) (opens, closes) = roll < 0.75 ? (new TimeOnly(6, 0), new TimeOnly(22, 0)) : (new TimeOnly(5, 30), new TimeOnly(23, 0));
        }
        var is24h = opens is null;

        IReadOnlyList<string> vehicleTypes;
        if (place.MotorbikeOnly)
        {
            vehicleTypes = [VehicleCategories.Motorbike];
        }
        else
        {
            var types = new List<string> { VehicleCategories.Car };
            if (rng.NextDouble() < 0.4) types.Add(VehicleCategories.Motorbike);
            if (rng.NextDouble() < 0.3) types.Add(VehicleCategories.Van);
            if (isTruckLot || rng.NextDouble() < 0.1) types.Add(VehicleCategories.Truck);
            vehicleTypes = types;
        }

        var (minRate, maxRate) = CarRateByCity.GetValueOrDefault(place.City, (10000, 25000));
        var hourly = place.Free ? 0
            : place.MotorbikeOnly ? RoundTo(rng.Next(3000, 6001), 1000)
            : RoundTo(rng.Next(minRate, maxRate + 1), 5000);
        var overnight = place.Free || !is24h || place.MotorbikeOnly ? 0 : RoundTo(rng.Next(30000, 80001), 10000);
        var covered = rng.NextDouble() < (isGarage ? 0.8 : 0.35);

        return new MockLot
        {
            Id = id,
            Code = $"LOT-{place.Area.ToUpperInvariant()}-{id:000}",
            Name = place.Name,
            Address = place.Address ?? place.AreaName,
            Area = place.AreaName,
            Latitude = place.Latitude,
            Longitude = place.Longitude,
            Phone = place.Phone,
            Rating = place.Rating,
            ReviewCount = place.Reviews,
            TotalCapacity = capacity,
            AvailableSpots = available,
            HourlyRate = hourly,
            OvernightRate = overnight,
            Opens = opens,
            Closes = closes,
            VehicleTypes = vehicleTypes,
            HasEvCharging = !place.MotorbikeOnly && rng.NextDouble() < 0.2,
            HasCoveredRoof = covered,
            HasElevator = covered && capacity >= 150 && rng.NextDouble() < 0.3,
            FreeSlotCodes = Slots($"P{id}-", Math.Min(available, 20))
        };
    }

    /// <summary>~10% of lots are full; the rest have 5–70% of capacity free.</summary>
    private static int RandomAvailability(int capacity, Random rng) =>
        rng.NextDouble() < 0.1 ? 0 : Math.Max(1, (int)(capacity * (0.05 + rng.NextDouble() * 0.65)));

    private static int RoundTo(int value, int step) => (int)Math.Round(value / (double)step) * step;

    private static Queue<string> Slots(string prefix, int count) =>
        new(Enumerable.Range(1, Math.Max(count, 0)).Select(n => $"{prefix}{n:00}"));
}
