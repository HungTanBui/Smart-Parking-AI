using System.Diagnostics;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Quick-lookup landmark directory: hand-picked places + 5,000 generated from OpenStreetMap (Data/Landmarks.json).</summary>
public class LandmarksTests
{
    [Fact]
    public void Directory_holds_at_least_five_thousand_places()
    {
        // Arrange
        const int expectedAtLeast = 5_000;

        // Act
        var count = Landmarks.All.Count;

        // Assert
        Assert.True(count >= expectedAtLeast, $"only {count} places");
    }

    [Fact]
    public void Every_place_lies_in_one_of_the_five_cities_with_parking_data()
    {
        // Arrange
        (double S, double W, double N, double E)[] cities =
        [
            (10.60, 106.50, 11.00, 106.90), (20.90, 105.50, 21.25, 105.95), (15.93, 108.10, 16.15, 108.32),
            (9.95, 105.65, 10.10, 105.85), (13.70, 109.15, 13.85, 109.30),
        ];

        // Act
        var outside = Landmarks.All.Where(p => !cities.Any(c =>
            p.Point.Latitude >= c.S && p.Point.Latitude <= c.N && p.Point.Longitude >= c.W && p.Point.Longitude <= c.E)).ToList();

        // Assert
        Assert.Empty(outside);
    }

    [Theory]
    [InlineData("gần ký túc xá khu B", "KTX khu B ĐHQG-HCM")]
    [InlineData("KTX khu A", "KTX khu A ĐHQG-HCM")]
    [InlineData("bãi gần F-Town 1", "FPT Software F-Town 1")]
    [InlineData("ftown 3", "FPT Software F-Town 3")]
    [InlineData("FPT Software HCM", "Khu FPT Software F-Town")]
    [InlineData("chợ Bến Thành", "Chợ Bến Thành")]
    [InlineData("Landmark 81", "Landmark 81")]
    [InlineData("bệnh viện Chợ Rẫy", "Bệnh viện Chợ Rẫy")]
    [InlineData("BV Chợ Rẫy", "Bệnh viện Chợ Rẫy")]
    [InlineData("bãi gửi xe gần EON Mall Tân Phú", "AEON Mall Tân Phú Celadon")]
    [InlineData("aeon bình tân", "AEON Mall Bình Tân")]
    [InlineData("bãi gần ĐH FPT quận 9", "Trường Đại học FPT TP.HCM")]
    [InlineData("đại học FPT Thủ Đức", "Trường Đại học FPT TP.HCM")]
    [InlineData("ĐH FPT Hà Nội", "Trường Đại học FPT Hà Nội")]
    public void Hand_picked_places_resolve_and_win_over_generated_ones(string keyword, string expected)
    {
        // Arrange
        var query = keyword;

        // Act
        var place = Landmarks.Find(query);

        // Assert
        Assert.Equal(expected, place?.Name);
    }

    [Theory]
    [InlineData("hồ Hoàn Kiếm", "Hồ Hoàn Kiếm", 21.029, 105.852)]
    [InlineData("Đại học Bách khoa Hà Nội", "Đại học Bách khoa Hà Nội", 21.005, 105.846)]
    [InlineData("AEON Mall Long Biên", "AEON Mall Long Biên", 21.027, 105.899)]
    [InlineData("Cầu Rồng", "Cầu Rồng", 16.061, 108.227)]
    [InlineData("chợ Hàn", "Chợ Hàn", 16.068, 108.224)]
    public void Generated_places_resolve_to_their_real_location(string keyword, string expected, double lat, double lng)
    {
        // Arrange
        const double toleranceDeg = 0.01;   // ~1 km

        // Act
        var place = Landmarks.Find(keyword);

        // Assert
        Assert.NotNull(place);
        Assert.Equal(expected, place.Name);
        Assert.InRange(place.Point.Latitude, lat - toleranceDeg, lat + toleranceDeg);
        Assert.InRange(place.Point.Longitude, lng - toleranceDeg, lng + toleranceDeg);
    }

    [Fact]
    public void A_chain_branch_resolves_only_with_its_street()
    {
        // Arrange
        const string withStreet = "Circle K Đường Trần Bình Trọng";

        // Act
        var branch = Landmarks.Find(withStreet);
        var bare = Landmarks.Find("Circle K");

        // Assert
        Assert.Equal(withStreet, branch?.Name);
        Assert.Null(bare);
    }

    [Theory]
    [InlineData("trường học")]
    [InlineData("chợ")]
    [InlineData("bệnh viện")]
    [InlineData("gần đây")]
    [InlineData("rẻ nhất")]
    [InlineData("còn chỗ trống")]
    [InlineData("Circle K")]
    public void Generic_words_and_bare_chain_names_do_not_resolve(string keyword)
    {
        // Arrange
        var query = keyword;

        // Act
        var place = Landmarks.Find(query);

        // Assert
        Assert.Null(place);
    }

    [Fact]
    public void A_lookup_stays_fast_with_thousands_of_places()
    {
        // Arrange
        string[] keywords = ["gần ký túc xá khu B", "bãi gần F-Town 1", "hồ Hoàn Kiếm", "quận 1", "không có chỗ này đâu"];
        Landmarks.Find("warm-up");
        var watch = Stopwatch.StartNew();

        // Act
        for (var i = 0; i < 100; i++)
            foreach (var k in keywords) Landmarks.Find(k);
        watch.Stop();

        // Assert
        var perLookupMs = watch.Elapsed.TotalMilliseconds / (100 * keywords.Length);
        Assert.True(perLookupMs < 20, $"{perLookupMs:F1} ms per lookup");
    }
}
