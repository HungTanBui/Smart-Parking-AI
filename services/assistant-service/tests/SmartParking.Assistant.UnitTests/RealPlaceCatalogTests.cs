using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.UnitTests;

/// <summary>
/// Quality checks for the real-place catalogue (Backend/Mock/Data/real-parking-places.json, built with
/// tools/mockdata/fetch_real_places.py). An old version put HCMC lots into a Hanoi area – this test keeps that bug from coming back.
/// </summary>
public class RealPlaceCatalogTests
{
    private static readonly PlaceCatalog Catalog = PlaceCatalog.Load(
            Path.Combine(AppContext.BaseDirectory, "Backend", "Mock", "Data", "real-parking-places.json"))
        ?? throw new InvalidOperationException("Catalogue not found in the test build folder.");

    [Fact]
    public void Catalog_has_hundreds_of_places_in_many_cities()
    {
        Assert.True(Catalog.Places.Count >= 400, $"Only {Catalog.Places.Count} places");
        Assert.True(Catalog.Places.Select(p => p.City).Distinct().Count() >= 8);
        Assert.Equal(5, Catalog.Campuses.Count);
    }

    [Fact]
    public void Every_place_lies_within_its_area_radius()
    {
        Assert.NotNull(Catalog.Areas);
        var areas = Catalog.Areas.ToDictionary(a => a.Code);

        foreach (var place in Catalog.Places)
        {
            Assert.True(areas.TryGetValue(place.Area, out var area), $"{place.Name}: area '{place.Area}' is not in the catalogue");
            Assert.Equal(area.City, place.City);
            var km = GeoMath.DistanceKm(area.Latitude, area.Longitude, place.Latitude, place.Longitude);
            Assert.True(km <= area.RadiusKm + 0.01, $"{place.Name} ({place.Address}) is {km:F1} km from the centre of {area.Name}");
        }
    }

    [Fact]
    public void No_place_duplicates_a_fixed_seed_lot()
    {
        // Fixed lots 1–12 are called by name/id in evals; a duplicate Google place → two "An Khang" lots with different ids.
        foreach (var lot in MockParkingSeed.Lots())
        {
            var duplicates = Catalog.Places
                .Where(p => GeoMath.DistanceKm(lot.Latitude, lot.Longitude, p.Latitude, p.Longitude) < 0.15)
                .Select(p => p.Name)
                .ToList();
            Assert.True(duplicates.Count == 0, $"Fixed lot #{lot.Id} {lot.Name} is duplicated: {string.Join(", ", duplicates)}");
        }
    }

    [Fact]
    public void Places_have_address_and_unique_identity()
    {
        Assert.All(Catalog.Places, p => Assert.False(string.IsNullOrWhiteSpace(p.Address), p.Name));
        // Truncated Google names ("… quận (") make the /demo page and assistant replies look broken.
        Assert.All(Catalog.Places, p => Assert.True(p.Name.Count(c => c == '(') == p.Name.Count(c => c == ')'), p.Name));
        Assert.Equal(Catalog.Places.Count, Catalog.Places.Select(p => (p.Name, p.Address, p.Latitude, p.Longitude)).Distinct().Count());
    }

    [Fact]
    public void Generated_lots_are_deterministic_for_a_seed()
    {
        var first = MockParkingGenerator.Generate(Catalog, new Random(42), 13, includePlaces: true, includeCampuses: true);
        var second = MockParkingGenerator.Generate(Catalog, new Random(42), 13, includePlaces: true, includeCampuses: true);

        Assert.Equal(Catalog.Places.Count + Catalog.Campuses.Count, first.Count);
        Assert.Equal(first.Select(l => (l.Id, l.AvailableSpots, l.HourlyRate)), second.Select(l => (l.Id, l.AvailableSpots, l.HourlyRate)));
        Assert.All(first, l => Assert.Contains(" – ", l.Area));   // "City – area" → the /demo page filters by city
    }
}
