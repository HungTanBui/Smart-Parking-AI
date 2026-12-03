using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Plan 27/11 GĐ 3: misspelt names are asked back, exact names pass.</summary>
public class DidYouMeanTests
{
    private static readonly IReadOnlyList<ParkingLotInfo> Lots =
        new MockParkingBackendClient(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance)
            .GetParkingLotsAsync(CancellationToken.None).GetAwaiter().GetResult();

    [Theory]
    [InlineData("Bãi Tao Đần còn chỗ không", "Bãi đỗ Công viên Tao Đàn")]     // wrong diacritics
    [InlineData("bai tao dan con cho khong", "Bãi đỗ Công viên Tao Đàn")]     // none at all (Khôi chose 27/11: ask)
    [InlineData("bãi Ladmark 81 còn chỗ không", "Bãi đỗ Landmark 81")]       // typo
    [InlineData("bãi gần Chợ Bến Thàng", "Chợ Bến Thành")]
    [InlineData("đưa cho tôi Ván Bài Đỗ", "bãi đỗ")]                          // Khôi 28/11: never read as a price question
    [InlineData("đặt chổ lúc 8 giờ mai", "đặt chỗ")]
    [InlineData("bãi ở 72 Lê Thánh Tôn còn chỗ không", "Bãi đỗ Vincom Center Đồng Khởi")]   // an address is always confirmed
    public void Asks_back(string message, string expected)
    {
        var question = DidYouMean.Find(message, Lots);

        Assert.NotNull(question);
        Assert.Contains(expected, question.Reply);
    }

    [Theory]
    [InlineData("Bãi Tao Đàn còn chỗ không")]
    [InlineData("bãi đỗ Landmark 81 giá bao nhiêu")]
    [InlineData("bãi gần Chợ Bến Thành")]
    [InlineData("giá bãi đỗ ở quận 1")]
    [InlineData("bai do nao gan nhat")]          // everyday phrase without diacritics: not asked
    [InlineData("Bãi đó còn chỗ không?")]        // "bãi đó" = that lot, not a misspelt "bãi đỗ" (review 28/11)
    [InlineData("giá bãi đó bao nhiêu")]
    [InlineData("chào bạn, hôm nay trời đẹp")]
    [InlineData("đặt chỗ lúc 3 giờ chiều mai 2 tiếng")]
    [InlineData("ok bấm xác nhận rồi đó, đặt cho tôi đi")]
    [InlineData("đặt cho mình ở bãi Tao Đàn")]
    public void Lets_exact_text_through(string message) => Assert.Null(DidYouMean.Find(message, Lots));

    [Fact]
    public void The_chip_sends_the_corrected_sentence_which_then_passes()
    {
        var question = DidYouMean.Find("Bãi Tao Đần còn chỗ không", Lots)!;

        var (label, corrected) = Assert.Single(question.Choices);
        Assert.Equal("Bãi Tao Đàn còn chỗ không", corrected);
        Assert.Contains("·", label);   // name · address
        Assert.Null(DidYouMean.Find(corrected, Lots));
    }

    [Theory]
    [InlineData("đúng", true)]
    [InlineData("Ừ", true)]
    [InlineData("đúng rồi nhé", true)]
    [InlineData("ok", true)]
    [InlineData("không phải", false)]
    [InlineData("Không phải", false)]
    [InlineData("bãi khác", null)]
    public void Reads_a_short_answer(string message, bool? expected) => Assert.Equal(expected, DidYouMean.Answer(message));
}
