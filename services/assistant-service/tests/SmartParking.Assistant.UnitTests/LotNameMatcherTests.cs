using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Lots named by a letter (Backend Lot2 seed: "Bãi xe nhiều tầng A", "Bãi xe ngoài trời B") are called "bãi A", "bãi B".</summary>
public class LotNameMatcherTests
{
    private static ParkingLotInfo Lot(int id, string name) =>
        new(id, $"lot-{id}", name, "Hồ Chí Minh", 10.7, 106.6, 10, 5, 0, 0, "24/7", true, false, false, false);

    private static readonly ParkingLotInfo[] Lots = [Lot(1, "Bãi xe nhiều tầng A"), Lot(2, "Bãi xe ngoài trời B"), Lot(3, "Bãi xe Thảo Điền")];

    [Theory]
    [InlineData("Bãi A còn chỗ không?", 1)]
    [InlineData("gợi ý chỗ đỗ ở bãi xe B", 2)]
    [InlineData("Bãi xe nhiều tầng A tầng nào còn chỗ", 1)]
    [InlineData("bãi thảo điền ở đâu", 3)]
    public void A_lot_is_found_by_its_letter_after_bai(string message, int expected) =>
        Assert.Equal(expected, Assert.Single(LotNameMatcher.FindMentioned(message, Lots)).Id);

    [Theory]
    [InlineData("loại A hay B tốt hơn?")]          // a letter not after "bãi"
    [InlineData("bãi nào còn chỗ?")]
    public void A_letter_alone_names_no_lot(string message) =>
        Assert.Empty(LotNameMatcher.FindMentioned(message, Lots));
}
