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
}
