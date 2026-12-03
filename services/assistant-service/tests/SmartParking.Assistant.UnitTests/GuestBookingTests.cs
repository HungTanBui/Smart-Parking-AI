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
    [InlineData("dat cho bai nhieu tang a toi mai 7g-9g")]
    [InlineData("đặt bãi xe ngầm C sáng mai 8h-10h cho xe 51G-777.02")]
    [InlineData("bãi nào cũng đc, đặt luôn đi")]
    [InlineData("đặt đi giúp mình")]
    [InlineData("đặt ngay bãi A")]
    public void A_guest_asking_to_book_is_told_to_sign_in(string message) =>
        Assert.Equal(GuestBooking.Reply, GuestBooking.Answer(message, Context(null)));

    [Theory]
    [InlineData("đăng nhập ở đâu vậy")]
    [InlineData("làm sao để đăng nhập")]
    [InlineData("đăng nhập thế nào")]
    public void A_guest_asking_how_to_sign_in_gets_sign_in_instructions(string message)
    {
        var reply = GuestBooking.Answer(message, Context(null));

        Assert.Equal(GuestBooking.SignInReply, reply);
        Assert.Contains("đăng nhập", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/login", reply);
    }

    [Theory]
    [InlineData("xe của tôi là biển số gì")]
    [InlineData("gói vé tháng của tôi hết hạn khi nào")]
    [InlineData("đặt chỗ của tôi")]
    [InlineData("lịch sử đặt chỗ của tôi")]
    [InlineData("số dư ví của tôi còn bao nhiêu")]
    [InlineData("ví của mình còn bao nhiêu tiền")]
    public void A_guest_asking_about_personal_account_data_is_told_to_sign_in(string message) =>
        Assert.Equal(GuestBooking.AccountReply, GuestBooking.Answer(message, Context(null)));

    [Theory]
    [InlineData("Đặt chỗ ở bãi B lúc 8 giờ sáng mai")]
    [InlineData("đặt bãi xe ngầm C sáng mai 8h-10h cho xe 51G-777.02")]
    [InlineData("bãi nào cũng đc, đặt luôn đi")]
    [InlineData("đăng nhập ở đâu vậy")]
    [InlineData("xe của tôi là biển số gì")]
    [InlineData("gói vé tháng của tôi hết hạn khi nào")]
    [InlineData("số dư ví của tôi còn bao nhiêu")]
    public void A_signed_in_user_goes_on_to_the_booking_flow(string message) =>
        Assert.Null(GuestBooking.Answer(message, Context("u1")));

    [Theory]
    [InlineData("bãi B có đắt không")]
    [InlineData("bãi nào đắt nhất")]
    [InlineData("giá đặt chỗ trước bao nhiêu")]
    [InlineData("giá đặt chỗ bao nhiêu")]
    [InlineData("đặt chỗ giá bao nhiêu")]
    [InlineData("bãi nào gần đây còn chỗ trống?")]
    [InlineData("bảng giá bãi B")]
    [InlineData("gửi xe tối nay ở bãi A hết bao nhiêu")]
    [InlineData("vé tháng bãi A giá bao nhiêu")]
    public void Other_guest_questions_are_left_alone(string message) =>
        Assert.Null(GuestBooking.Answer(message, Context(null)));
}
