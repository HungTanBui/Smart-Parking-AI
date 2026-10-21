using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

public class ProfileQuestionTests
{
    private static ToolContext Context(string? userId, UserProfile? profile) => new()
    {
        ConversationId = "c1", UserId = userId, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5), Profile = profile
    };

    private static readonly UserProfile Khoi = new("Đào Minh Khôi", "0901234567", "d***@gmail.com");

    [Theory]
    [InlineData("tên của tôi là gì?")]
    [InlineData("Tên tôi là gì vậy")]
    [InlineData("tôi tên gì")]
    [InlineData("bạn có biết tôi là ai không?")]
    [InlineData("số điện thoại của tôi là bao nhiêu")]
    [InlineData("SĐT của mình")]
    [InlineData("email của tôi là gì")]
    public void A_question_about_the_users_own_profile_is_answered_from_it(string message)
    {
        // Act
        var answer = ProfileQuestion.Answer(message, Context("u1", Khoi));

        // Assert
        Assert.Equal("Theo hồ sơ tài khoản, bạn là **Đào Minh Khôi** (số điện thoại 0901234567, email d***@gmail.com).", answer);
    }

    [Theory]
    [InlineData("bãi Nguyễn Huệ còn chỗ không?")]
    [InlineData("xe của tôi đâu")]
    [InlineData("bạn tên là gì")]
    [InlineData("đặt chỗ cho tôi lúc 8h")]
    public void Other_questions_go_to_the_model(string message)
    {
        // Act + Assert
        Assert.Null(ProfileQuestion.Answer(message, Context("u1", Khoi)));
    }

    [Fact]
    public void A_guest_or_a_missing_profile_gets_a_plain_explanation()
    {
        // Act
        var guest = ProfileQuestion.Answer("tôi là ai", Context(null, null));
        var noProfile = ProfileQuestion.Answer("tôi là ai", Context("u1", null));
        var noPhone = ProfileQuestion.Answer("tôi là ai", Context("u1", Khoi with { PhoneNumber = null }));

        // Assert
        Assert.Contains("chưa đăng nhập", guest);
        Assert.Contains("chưa lấy được hồ sơ", noProfile);
        Assert.Contains("chưa cập nhật số điện thoại", noPhone);
    }
}
