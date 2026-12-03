using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Domain.Enums;

namespace SmartParking.Assistant.UnitTests;

public class LotComparisonTests
{
    private static readonly ParkingLotInfo LotA = new(1, "a", "Bãi xe nhiều tầng A", "332 Tô Hiến Thành", 10.77, 106.66,
        401, 74, 10000, 0, "24/7", true, false, true, true) { PriceNote = "gửi không quá 15 phút miễn phí; 30.000đ cho 90 phút đầu" };

    private static readonly ParkingLotInfo LotB = new(2, "b", "Bãi xe ngoài trời B", "Đường số 1", 10.78, 106.67,
        232, 0, 10000, 0, "24/7", true, true, false, false);

    private static readonly ParkingLotInfo LotC = new(3, "c", "Bãi xe ngầm C", "15 Lê Lợi, Quận 1", 10.77, 106.70,
        258, 256, 20000, 0, "24/7", true, true, true, true) { Area = "TP.HCM – Quận 1" };

    [Fact]
    public void A_comparison_lists_only_the_real_lots_and_picks_the_one_with_room_for_a_car()
    {
        // Act
        var reply = LotComparison.Answer("so sánh ưu nhược điểm hai bãi, nên chọn bãi nào cho xe 7 chỗ", [LotA, LotB]);

        // Assert
        Assert.NotNull(reply);
        Assert.Contains("- **Bãi xe nhiều tầng A**: còn 74/401 chỗ, có mái che, không có ô sạc", reply);
        Assert.Contains("30.000đ cho 90 phút đầu", reply);
        Assert.Contains("- **Bãi xe ngoài trời B**: còn 0/232 chỗ, ngoài trời, có ô sạc xe điện", reply);
        Assert.EndsWith("Với ô tô, bạn chọn **Bãi xe nhiều tầng A** nhé.", reply);
    }

    [Theory]
    [InlineData("so sánh giá gửi xe 2 tiếng ở các bãi")]   // PriceQuestion
    [InlineData("bãi nào gần đây còn chỗ?")]
    public void Other_questions_are_left_alone(string message) =>
        Assert.Null(LotComparison.Answer(message, [LotA, LotB]));

    [Theory]
    [InlineData("địa chỉ bãi xe ngầm C")]
    [InlineData("bãi xe ngầm C ở đâu?")]
    [InlineData("vị trí bãi xe ngầm C")]
    public void Address_questions_include_the_lots_address(string message)
    {
        var reply = LotComparison.Answer(message, [LotA, LotB, LotC]);

        Assert.NotNull(reply);
        Assert.Contains(LotC.Address, reply);
        Assert.Contains(LotC.Name, reply);
    }

    [Theory]
    [InlineData("xe của tôi đang đỗ ở đâu?")]
    [InlineData("bãi xe ngầm C ở đâu, đi mất bao lâu?")]
    [InlineData("vị trí ô đỗ ở bãi xe ngầm C")]
    public void Non_address_questions_are_not_treated_as_address_lookups(string message) =>
        Assert.Null(LotComparison.Answer(message, [LotA, LotB, LotC]));

    [Fact]
    public void Most_free_spots_ranks_by_absolute_count_across_all_lots_skipping_unknown()
    {
        var lotA380 = LotA with { AvailableSpots = 380 };
        var reply = LotComparison.Answer("bãi nào đang còn nhiều chỗ nhất", [LotC, lotA380, LotB]);

        Assert.NotNull(reply);
        Assert.StartsWith("Bãi đang còn nhiều chỗ trống nhất là **Bãi xe nhiều tầng A** (còn 380/401 chỗ):", reply);

        var manyLots = new[]
        {
            LotC,
            LotB,
            LotA with { Id = 4, Name = "Bãi 4", AvailableSpots = 10 },
            LotA with { Id = 5, Name = "Bãi 5", AvailableSpots = 20 },
            LotA with { Id = 6, Name = "Bãi 6", AvailableSpots = 999, SpotsUnknown = true },
            LotA with { Id = 7, Name = "Bãi 7", AvailableSpots = 450 }
        };
        var manyReply = LotComparison.Answer("bãi nào đang còn nhiều chỗ nhất?", manyLots);
        Assert.NotNull(manyReply);
        Assert.StartsWith("Bãi đang còn nhiều chỗ trống nhất là **Bãi 7** (còn 450/401 chỗ):", manyReply);
        Assert.DoesNotContain("Bãi 6", manyReply);
    }

    [Theory]
    [InlineData("bãi nào gần đây còn nhiều chỗ nhất?")]
    [InlineData("bãi nào ở quận 1 còn nhiều chỗ nhất?")]
    [InlineData("bãi nào có sạc còn nhiều chỗ nhất?")]
    public void Filtered_most_free_spots_questions_are_left_to_search_tools(string message) =>
        Assert.Null(LotComparison.Answer(message, [LotA, LotB, LotC]));
}
