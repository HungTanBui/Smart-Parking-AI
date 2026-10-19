using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Days said in words, asked on Friday 16/10/2026 10:00.</summary>
public class DayMentionTests
{
    private static readonly DateTimeOffset Friday = new(2026, 10, 16, 10, 0, 0, TimeSpan.FromHours(7));

    [Theory]
    [InlineData("gửi 3 tiếng từ 8 giờ sáng thứ hai tới", "2026-10-19")]
    [InlineData("thứ 2 lúc 8h", "2026-10-19")]
    [InlineData("đặt chỗ thứ bảy", "2026-10-17")]
    [InlineData("thứ 7 tuần sau", "2026-10-24")]
    [InlineData("thứ hai tuần tới", "2026-10-19")]
    [InlineData("chủ nhật này 9h", "2026-10-18")]
    [InlineData("CN 9h", "2026-10-18")]
    [InlineData("thứ năm", "2026-10-22")]
    [InlineData("thứ sáu tới", "2026-10-23")]          // "tới" on that very day = next week
    [InlineData("thứ sáu tối 7h", "2026-10-16")]       // "tối" = this evening, not "tới" (both fold to "toi")
    [InlineData("thu sau toi", "2026-10-23")]          // typed without diacritics: read as "tới"
    [InlineData("8h sáng mai", "2026-10-17")]
    [InlineData("mai 8h", "2026-10-17")]
    [InlineData("ngày mai", "2026-10-17")]
    [InlineData("tối nay", "2026-10-16")]
    [InlineData("ngày kia", "2026-10-18")]
    public void Reads_the_day_named_in_words(string message, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), DayMention.Find(message, Friday)!.Date);

    [Theory]
    [InlineData("gửi 2 tiếng từ 8h")]                         // no day
    [InlineData("thứ hai hoặc thứ ba 8h")]                    // two days
    [InlineData("thứ hai 20/10 lúc 8h")]                      // numeric date wins: the model reads it fine
    [InlineData("ngày 20 lúc 8h")]
    [InlineData("bãi trên đường Mai Chí Thọ")]                // "Mai" is a name
    [InlineData("gửi một tiếng")]                             // "mot" = một
    [InlineData("mai mốt mình ghé")]                          // "some day"
    public void Makes_no_guess_when_unsure(string message) =>
        Assert.Null(DayMention.Find(message, Friday));

    [Fact]
    public void A_bare_weekday_said_on_that_day_may_mean_today()
    {
        var day = DayMention.Find("thứ sáu 18h", Friday)!;

        Assert.Equal(DateOnly.Parse("2026-10-16"), day.Date);
        Assert.True(day.TodayIfNotPast);
    }
}
