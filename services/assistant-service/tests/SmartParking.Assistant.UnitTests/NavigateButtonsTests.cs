using SmartParking.Assistant.Application.DTOs;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

/// <summary>"Chỉ đường" buttons must match the lots the reply lists, not every lot the tool returned.</summary>
public class NavigateButtonsTests
{
    private static AssistantTurnResult TurnWith(params string[] lotNames)
    {
        var turn = new AssistantTurnResult { ConversationId = "c1" };
        for (var i = 0; i < lotNames.Length; i++)
            turn.Actions.Add(new AssistantAction("navigate", AssistantAction.NavigateLabelPrefix + lotNames[i], $"https://maps/{i}", i));
        turn.Actions.Add(AssistantAction.ContactSupport("1900"));
        return turn;
    }

    [Fact]
    public void Only_lots_named_in_the_reply_keep_their_button()
    {
        // Arrange
        var turn = TurnWith("Bãi giữ xe Chung Cư C8", "Bãi gửi xe 20k/Chiếc", "Bãi Giữ Xe An Khang");

        // Act
        turn.KeepNavigateButtonsNamedIn("Mình tìm được: **bai giu xe chung cu C8** – cách 0,4 km; Bãi Giữ Xe An Khang – 1,5 km.");

        // Assert
        Assert.Equal(["Bãi giữ xe Chung Cư C8", "Bãi Giữ Xe An Khang"],
            turn.Actions.Where(a => a.Type == "navigate").Select(a => a.Label[AssistantAction.NavigateLabelPrefix.Length..]));
        Assert.Contains(turn.Actions, a => a.Type != "navigate");   // other buttons untouched
    }

    [Fact]
    public void A_reply_naming_no_lot_keeps_every_button()
    {
        // Arrange
        var turn = TurnWith("Bãi A", "Bãi B");

        // Act
        turn.KeepNavigateButtonsNamedIn("Mình tìm được 2 bãi gần bạn, bấm nút bên dưới để xem đường đi nhé.");

        // Assert
        Assert.Equal(3, turn.Actions.Count);
    }
}
