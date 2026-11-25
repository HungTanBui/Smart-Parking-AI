using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Infrastructure.Backend.Mock;

namespace SmartParking.Assistant.UnitTests;

/// <summary>
/// /demo page (09/10/2026): in a long conversation, "Tìm bãi giữ xe giá rẻ nhất ở quận 1" made the model call search_nearby_parking_lots
/// around GPS in Thủ Đức. The tool detects the area the user named so the model is made to look it up with get_parking_lots.
/// </summary>
public class AreaMentionTests
{
    // The exact area set the /demo page uses: 12 fixed lots + the real-place catalogue.
    private static readonly IReadOnlyList<string?> Lots =
    [
        .. MockParkingSeed.Lots().Select(l => l.Area),
        .. MockParkingGenerator.Generate(
            PlaceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Backend", "Mock", "Data", "real-parking-places.json"))!,
            new Random(42), 13, includePlaces: true, includeCampuses: true).Select(l => l.Area)
    ];

    [Theory]
    [InlineData("Tìm bãi giữ xe giá rẻ nhất ở quận 1", "Quận 1")]
    [InlineData("bãi nào ở quận 10 còn chỗ", "Quận 10")]
    [InlineData("tìm bãi quận 3 có mái che", "Quận 3")]
    [InlineData("có bãi nào tại Đà Nẵng không", "Đà Nẵng")]
    [InlineData("bãi đỗ khu vực cau giay", "Cầu Giấy")]
    public void Finds_area_the_user_names(string message, string expected) =>
        Assert.Equal(expected, AreaMention.Find(message, Lots));

    [Theory]
    [InlineData("bãi gần nhất còn chỗ")]
    [InlineData("bãi gần xa lộ Hà Nội")]          // a road name in HCMC, not the city of Hanoi
    [InlineData("giá thuê bãi theo tháng bao nhiêu")] // "thue" contains "hue"
    [InlineData("bãi rẻ nhất gần đây có sạc điện")]
    public void Ignores_messages_without_an_area(string message) =>
        Assert.Null(AreaMention.Find(message, Lots));

    [Theory]
    [InlineData("tp.hcm – quan 10", "quan 1", false)]
    [InlineData("tp.hcm – quan 1 – ben thanh", "quan 1", true)]
    [InlineData("bai do vincom center", "vinc", true)]    // partial word matches still work as before
    [InlineData("so 12 le loi", "2 le loi", false)]
    public void ContainsTerm_keeps_numbers_whole(string text, string term, bool expected) =>
        Assert.Equal(expected, TextSearch.ContainsTerm(text, term));
}
