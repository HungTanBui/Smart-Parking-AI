using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.UnitTests;

public class ShiftAndEndMentionTests
{
    [Theory]
    [InlineData("à đến 10h thôi", "17:00", false, "22:00")]
    [InlineData("đến 9h tối", null, false, "21:00")]
    [InlineData("tới 9 giờ", "17:00", false, "21:00")]
    [InlineData("tới 9 giờ tối", null, false, "21:00")]
    [InlineData("đến 8:30", "07:00", false, "08:30")]
    [InlineData("9h", "17:00", true, "21:00")]
    [InlineData("9 giờ", "17:00", true, "21:00")]
    [InlineData("9g30", "17:00", true, "21:30")]
    [InlineData("9h tối", null, true, "21:00")]
    [InlineData("à 9h", "17:00", true, "21:00")]
    [InlineData("9h nhé", "17:00", true, "21:00")]
    [InlineData("9h thôi", "17:00", true, "21:00")]
    [InlineData("tới 9h nha", "17:00", true, "21:00")]
    [InlineData("đến 23h", "22:00", false, "23:00")]
    [InlineData("đến 6h sáng", "22:00", false, "06:00")]
    public void Reads_standalone_end_clock(string message, string? start, bool bare, string expected)
    {
        var end = DurationMention.FindEnd(message, start is null ? null : TimeOnly.Parse(start), bare);

        Assert.NotNull(end);
        Assert.Equal(TimeOnly.Parse(expected), end.Value);
    }

    [Theory]
    [InlineData("9h", "17:00", false)]
    [InlineData("toi 9h", "17:00", false)]
    [InlineData("từ 5g đến 9g", "17:00", false)]
    [InlineData("từ 5g đến 9g tối", "17:00", false)]
    [InlineData("bây giờ đến 6h sáng mai", null, false)]
    [InlineData("đến bãi A", "17:00", false)]
    [InlineData("gửi 2 tiếng", "17:00", false)]
    [InlineData("tới 3 xe", "17:00", false)]
    [InlineData("đặt chỗ lúc 9h", "17:00", false)]
    [InlineData("đặt chỗ lúc 9h", "17:00", true)]
    [InlineData("đến 25h", null, false)]
    public void Ignores_messages_without_a_standalone_end_clock(string message, string? start, bool bare) =>
        Assert.Null(DurationMention.FindEnd(message, start is null ? null : TimeOnly.Parse(start), bare));

    [Theory]
    [InlineData("lùi 1 tiếng", "Later", 60)]
    [InlineData("dời trễ 1 tiếng", "Later", 60)]
    [InlineData("dời trễ 30 phút", "Later", 30)]
    [InlineData("sớm hơn 30 phút", "Earlier", 30)]
    [InlineData("lùi sớm hơn 30 phút", "Earlier", 30)]
    [InlineData("kéo dài thêm 1 tiếng", "Extend", 60)]
    [InlineData("gửi thêm 2 tiếng", "Extend", 120)]
    [InlineData("lui nua tieng", "Later", 30)]
    [InlineData("lùi thêm 1 tiếng", "Later", 60)]
    [InlineData("gia hạn 1 tiếng rưỡi", "Extend", 90)]
    public void Reads_a_time_shift_or_extension(string message, string expectedKind, int expectedMinutes) =>
        Assert.Equal(new ShiftMention.Shift(Enum.Parse<ShiftMention.Kind>(expectedKind), expectedMinutes), ShiftMention.Find(message));

    [Theory]
    [InlineData("gửi 3 tiếng")]
    [InlineData("đặt thêm chỗ thứ 7 nữa")]
    [InlineData("thêm xe 30A-678.90 nữa")]
    [InlineData("sớm nhất là mấy giờ")]
    [InlineData("từ 5g đến 9g")]
    [InlineData("thêm từ 5g đến 7g")]
    public void Ignores_messages_that_are_not_a_shift(string message) =>
        Assert.Null(ShiftMention.Find(message));

    [Theory]
    [InlineData("thôi quay lại bãi lúc nãy", true)]
    [InlineData("bãi cũ đi", true)]
    [InlineData("quay lai bai luc nay", true)]
    [InlineData("bãi hồi nãy", true)]
    [InlineData("bãi lúc này còn chỗ không", false)]
    [InlineData("đổi bãi B", false)]
    [InlineData("bãi xe ngoài trời A", false)]
    public void Detects_references_to_the_previous_lot(string message, bool expected) =>
        Assert.Equal(expected, BookingPhrases.MentionsPreviousLot(message));
}
