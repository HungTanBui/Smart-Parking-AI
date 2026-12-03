using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.UnitTests;

public class FromNowMentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 14, 30, 20, TimeSpan.FromHours(7));

    [Theory]
    [InlineData("baygio den 6h sangmai", "2026-12-02T14:32", 928)]        // live test 02/12: became 18:00–19:00
    [InlineData("bây giờ đến 6h sáng mai mà", "2026-12-02T14:32", 928)]
    [InlineData("đặt từ bây giờ tới 9 giờ tối", "2026-12-02T14:32", 388)]
    [InlineData("bh den 10h", "2026-12-02T14:32", 1168)]                   // 10:00 has passed today → tomorrow
    public void Reads_a_stay_from_now_until_a_clock_time(string message, string start, int minutes)
    {
        var stay = DurationMention.FindFromNow(message, Now);

        Assert.NotNull(stay);
        Assert.Equal(start, $"{stay.Value.Start:yyyy-MM-dd'T'HH:mm}");
        Assert.Equal(minutes, stay.Value.Minutes);
    }

    [Theory]
    [InlineData("từ 8h đến 10h sáng mai")]
    [InlineData("bây giờ bãi nào còn chỗ")]
    [InlineData("gửi 2 tiếng")]
    public void Ignores_messages_without_a_from_now_range(string message) =>
        Assert.Null(DurationMention.FindFromNow(message, Now));

    [Fact]
    public void FindStart_ignores_from_now_phrases_including_unaccented_sang_and_g_clock()
    {
        var lateNight = new DateTimeOffset(2026, 12, 4, 2, 3, 0, TimeSpan.FromHours(7));
        const string msg = "xe điện, bãi gần nhấc, bây giờ đến 9h sang";

        Assert.Null(DurationMention.FindStart(msg, lateNight));
        var stay = DurationMention.FindFromNow(msg, lateNight);
        Assert.NotNull(stay);
        Assert.Equal("2026-12-04T02:05", $"{stay.Value.Start:yyyy-MM-dd'T'HH:mm}");
        Assert.Equal(415, stay.Value.Minutes);

        var withG = DurationMention.FindFromNow("bây giờ đến 9g sáng", lateNight);
        Assert.NotNull(withG);
        Assert.Equal(415, withG.Value.Minutes);
    }

    [Fact]
    public void Reads_tomorrow_typed_without_a_space() =>
        Assert.Equal(new DateOnly(2026, 12, 3), DayMention.Find("6h sangmai", Now)?.Date);
}
