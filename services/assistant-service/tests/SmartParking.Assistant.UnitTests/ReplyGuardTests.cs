using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

public class ReplyGuardTests
{
    private const string Note = " (Hệ thống tạm chưa lấy được số chỗ, bạn hỏi lại sau ít phút nhé.)";

    [Theory]
    [InlineData("**Bãi xe Nguyễn Huệ** hiện còn chỗ.", "**Bãi xe Nguyễn Huệ** hiện chưa rõ số chỗ trống.")]
    [InlineData("Bãi xe Nguyễn Huệ – cách 0,6 km, còn **401/401** chỗ, mở cửa 24/7", "Bãi xe Nguyễn Huệ – cách 0,6 km, chưa rõ số chỗ trống, mở cửa 24/7")]
    [InlineData("Bãi xe Nguyễn Huệ đã hết chỗ trống.", "Bãi xe Nguyễn Huệ chưa rõ số chỗ trống.")]
    [InlineData("Bãi xe Nguyễn Huệ còn 12 chỗ trống, giá 30.000đ.", "Bãi xe Nguyễn Huệ chưa rõ số chỗ trống, giá 30.000đ.")]
    public void A_spot_claim_without_a_count_is_replaced(string reply, string expected)
    {
        // Act
        var result = ReplyGuard.WithoutSpotClaims(reply);

        // Assert
        Assert.Equal(expected + Note, result);
    }

    [Fact]
    public void A_reply_without_a_spot_claim_is_kept()
    {
        // Arrange
        const string reply = "Gửi 3 tiếng tại Bãi xe Nguyễn Huệ ước tính 50.000đ. Vé tháng còn 5 suất.";

        // Act + Assert
        Assert.Same(reply, ReplyGuard.WithoutSpotClaims(reply));
    }

    [Fact]
    public void A_round_of_only_not_ready_features_is_answered_word_for_word()
    {
        // Arrange
        var account = ToolResult.Error(ToolRegistry.NotAvailable, "Xin lỗi bạn nhé, phần tài khoản mình chưa hỗ trợ được.");
        var reservations = ToolResult.Error(ToolRegistry.NotAvailable, "Xin lỗi bạn nhé, phần xem chỗ đã đặt mình chưa hỗ trợ được.");

        // Act
        var single = ReplyGuard.NotAvailableReply([account]);
        var two = ReplyGuard.NotAvailableReply([account, reservations, account]);

        // Assert
        Assert.Equal(account.ErrorMessage, single);
        Assert.Equal($"{account.ErrorMessage} {reservations.ErrorMessage}", two);
    }

    [Fact]
    public void A_round_with_real_data_or_another_error_is_left_to_the_model()
    {
        // Arrange
        var notReady = ToolResult.Error(ToolRegistry.NotAvailable, "Xin lỗi bạn nhé, phần tài khoản mình chưa hỗ trợ được.");

        // Act + Assert
        Assert.Null(ReplyGuard.NotAvailableReply([notReady, ToolResult.Ok(new { lots = 1 })]));
        Assert.Null(ReplyGuard.NotAvailableReply([notReady, ToolResult.Error("BACKEND_ERROR", "Hệ thống đang gặp sự cố…")]));
        Assert.Null(ReplyGuard.NotAvailableReply([]));
    }

    [Theory]
    [InlineData("two_wheeler", "Đi ô tô tới Bãi xe Thảo Điền mất khoảng 14 phút.", "Đi xe máy tới Bãi xe Thảo Điền mất khoảng 14 phút.")]
    [InlineData("walking", "Nếu đi ô tô thì mất 2 phút.", "Nếu đi bộ thì mất 2 phút.")]
    [InlineData("transit", "Đi ô tô tới bãi mất 20 phút.", "Đi xe buýt tới bãi mất 20 phút.")]
    [InlineData("driving", "Đi ô tô tới bãi mất 2 phút.", "Đi ô tô tới bãi mất 2 phút.")]
    [InlineData("two_wheeler", "Bãi này chỉ nhận ô tô, đi xe máy mất 5 phút.", "Bãi này chỉ nhận ô tô, đi xe máy mất 5 phút.")]
    public void A_route_reply_names_the_travel_mode_that_was_looked_up(string mode, string reply, string expected) =>
        Assert.Equal(expected, ReplyGuard.WithTravelMode(reply, mode));
}
