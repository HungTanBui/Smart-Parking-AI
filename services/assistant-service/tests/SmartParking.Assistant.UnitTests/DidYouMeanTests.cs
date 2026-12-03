using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Plan 27/11 GĐ 3 (updated 03/12): unique folded lot names resolve silently; typos, ties and addresses are asked back.</summary>
public class DidYouMeanTests
{
    private static readonly IReadOnlyList<ParkingLotInfo> Lots =
        new MockParkingBackendClient(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance)
            .GetParkingLotsAsync(CancellationToken.None).GetAwaiter().GetResult();

    [Theory]
    [InlineData("bãi Ladmark 81 còn chỗ không", "Bãi đỗ Landmark 81")]       // typo
    [InlineData("bãi gần Chợ Bến Thàng", "Chợ Bến Thành")]
    [InlineData("đưa cho tôi Ván Bài Đỗ", "bãi đỗ")]                          // Khôi 28/11: never read as a price question
    [InlineData("đặt chổ lúc 8 giờ mai", "đặt chỗ")]
    [InlineData("bãi ở 72 Lê Thánh Tôn còn chỗ không", "Bãi đỗ Vincom Center Đồng Khởi")]   // an address is always confirmed
    public void Asks_back(string message, string expected)
    {
        var question = DidYouMean.Find(message, Lots);

        Assert.NotNull(question);
        Assert.NotNull(question.Reply);
        Assert.Contains(expected, question.Reply);
    }

    [Theory]
    [InlineData("bai tao dan con cho khong", "Tao Đàn")]          // no diacritics, unique lot (Khôi 03/12)
    [InlineData("Bãi Tao Đần còn chỗ không", "Tao Đàn")]          // wrong diacritics, folds to unique lot
    [InlineData("bai hoang quan 2 con cho khong", "Hoàng Quân 2")]
    [InlineData("nha xe tan son nhat gia bao nhieu", "Tân Sơn Nhất")]
    [InlineData("đặt chổ bãi tao dan", "đặt chỗ bãi Tao Đàn")]    // intent phrase fixed along with the resolved lot
    public void Resolves_unique_folded_lot_silently(string message, string expected)
    {
        var question = DidYouMean.Find(message, Lots);

        Assert.NotNull(question);
        Assert.Null(question.Reply);
        Assert.Empty(question.Choices);
        Assert.NotNull(question.Resolved);
        Assert.Contains(expected, question.Resolved);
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
        var question = DidYouMean.Find("bãi Ladmark 81 còn chỗ không", Lots)!;

        var (label, corrected) = Assert.Single(question.Choices);
        Assert.Equal("bãi Landmark 81 còn chỗ không", corrected);
        Assert.Contains("·", label);   // name · address
        Assert.Null(DidYouMean.Find(corrected, Lots));
    }

    // QA campaign 02/12 r3 (A-NR-07, C-L-03/05/07, D-TP-01/03/05): the live lot names typed without or with wrong diacritics
    [Theory]
    [InlineData("dat cho bai xe ngoai troi B toi mai tu 19h den 21h", "ngoài trời B")]
    [InlineData("dat cho bai xe nhieu tang A toi mai 19h den 21h xe 51K-111.11", "tầng A")]
    [InlineData("dat chox bai xe ngoai troi B saang mai 8h dden 10h xe 51K-111.11", "ngoài trời B")]
    [InlineData("Book a spot at Bai xe ngoai troi B tomorrow 8am to 10am for 51K-111.11", "ngoài trời B")]
    [InlineData("dat cho bai nhieu tang a mai 8h toi 2 tieng", "tầng A")]
    [InlineData("mik mun dac cho bai ngam c sang mai 8g", "ngầm C")]
    [InlineData("đặt chổ bãi ngoài trơi D ngày kia 9g sang đến trưa 12g", "đặt chỗ bãi ngoài trời D")]
    public void Live_lot_names_resolve_without_a_question(string message, string expected)
    {
        var a = Lots[0] with { Id = 501, Name = "Bãi xe nhiều tầng A", Address = "332 Tô Hiến Thành, Diên Hồng" };
        var live = new List<ParkingLotInfo>
        {
            a, a with { Id = 502, Name = "Bãi xe ngoài trời B", Address = "550 Cách Mạng Tháng Tám, Nhiêu Lộc" },
            a with { Id = 503, Name = "Bãi xe ngầm C", Address = "12 Lê Duẩn, Bến Nghé" },
            a with { Id = 504, Name = "Bãi xe ngoài trời D", Address = "1 Võ Văn Ngân, Linh Chiểu" }
        };

        var question = DidYouMean.Find(message, live);

        Assert.True(question is { Reply: null }, question?.Reply);
        Assert.Contains(expected, question.Resolved);
    }

    [Fact]
    public void Asks_when_several_lots_share_the_folded_name()
    {
        var sharedLots = new List<ParkingLotInfo>
        {
            Lots[0] with { Id = 1, Name = "Bãi đỗ Công viên Tao Đàn", Address = "Đường Trương Định, Quận 1" },
            Lots[0] with { Id = 2, Name = "Bãi xe Tao Đàn", Address = "55B Nguyễn Thị Minh Khai, Quận 1" }
        };

        var question = DidYouMean.Find("bai tao dan con cho khong", sharedLots);

        Assert.NotNull(question);
        Assert.NotNull(question.Reply);
        Assert.Contains("Bãi đỗ Công viên Tao Đàn", question.Reply);
        Assert.Contains("Bãi xe Tao Đàn", question.Reply);
        Assert.Equal(2, question.Choices.Count);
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
