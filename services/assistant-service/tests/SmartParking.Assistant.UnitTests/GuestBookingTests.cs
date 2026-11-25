using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

public class GuestBookingTests
{
    private static ToolContext Context(string? userId) => new()
    {
        ConversationId = "c1", UserId = userId, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
    };

    [Theory]
    [InlineData("dat cho o bai B luc 8 gio sang mai trong 2 tieng")]
    [InlineData("Đặt chỗ ở bãi B lúc 8 giờ sáng mai trong 2 tiếng")]
    [InlineData("đặt chỗ trước giúp mình")]
    [InlineData("giữ chỗ cho mình ở bãi A")]
    [InlineData("huỷ chỗ mình đã đặt")]
    public void A_guest_asking_to_book_is_told_to_sign_in(string message) =>
        Assert.Equal(GuestBooking.Reply, GuestBooking.Answer(message, Context(null)));

    [Theory]
    [InlineData("Đặt chỗ ở bãi B lúc 8 giờ sáng mai")]
    public void A_signed_in_user_goes_on_to_the_booking_flow(string message) =>
        Assert.Null(GuestBooking.Answer(message, Context("u1")));

    [Theory]
    [InlineData("bãi B có đắt không")]
    [InlineData("giá đặt chỗ trước bao nhiêu")]
    [InlineData("bãi nào gần đây còn chỗ trống?")]
    [InlineData("bảng giá bãi B")]
    public void Other_guest_questions_are_left_alone(string message) =>
        Assert.Null(GuestBooking.Answer(message, Context(null)));
}
