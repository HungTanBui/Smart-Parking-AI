using System.Text.Json.Nodes;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Plan 27/11 phase 1: a reservation never runs on a made-up time, and the time of day is the user's.</summary>
public class BookingTimeTests
{
    [Theory]
    [InlineData("đặt bãi B 3 giờ chiều mai 2 tiếng", 15 * 60, false)]
    [InlineData("dat bai B 3 gio chieu mai 2 tieng", 15 * 60, false)]
    [InlineData("vào lúc 15h", 15 * 60, false)]
    [InlineData("8h30 sáng mai", 8 * 60 + 30, false)]
    [InlineData("8 giờ rưỡi tối nay", 20 * 60 + 30, false)]
    [InlineData("7h tối nay", 19 * 60, false)]
    [InlineData("7h toi nay", 19 * 60, false)]
    [InlineData("7h tối", 19 * 60, false)]
    [InlineData("từ 8h đến 11h sáng mai", 8 * 60, false)]
    [InlineData("12 giờ trưa", 12 * 60, false)]
    [InlineData("3 giờ", 3 * 60, true)]
    [InlineData("7h tới", 7 * 60, true)]
    [InlineData("7h toi", 7 * 60, true)]
    public void Reads_the_start_clock(string message, int minutes, bool ambiguous) =>
        Assert.Equal(new ClockMention.Clock(minutes, ambiguous), ClockMention.Find(message));

    [Theory]
    [InlineData("gửi 3 giờ hết bao nhiêu")]   // a stay, not a clock
    [InlineData("gửi 2 tiếng")]
    [InlineData("lúc 8h hay 10h sáng")]       // two different starts → no guess
    [InlineData("bãi Tao Đàn còn chỗ không")]
    public void No_start_clock(string message) => Assert.Null(ClockMention.Find(message));

    [Theory]
    [InlineData("đặt chỗ bãi B", ToolGrounding.StartTimeNotStated)]
    [InlineData("đặt bãi B 2 tiếng", ToolGrounding.StartTimeNotStated)]
    [InlineData("đặt bãi B 3 giờ chiều mai", ToolGrounding.DurationNotStated)]
    [InlineData("đặt bãi B 3 giờ mai 2 tiếng", ToolGrounding.AmbiguousClock)]
    [InlineData("đặt bãi B 3 giờ chiều mai 2 tiếng", null)]
    [InlineData("đặt bãi B từ 8h đến 11h sáng mai", null)]
    [InlineData("đặt bãi B ngay bây giờ, 1 tiếng", null)]
    public void Reservation_needs_the_users_own_times(string message, string? error)
    {
        var history = new List<LlmMessage>
        {
            LlmMessage.ToolResultFor(Call("get_parking_lots", "{}"), Payload("""{"data":{"lots":[{"lot_id":2}]}}""")),
            LlmMessage.User(message),
        };
        var call = Call("prepare_reservation", """{"lot_id":2,"start_time":"2026-11-28T10:00","duration_minutes":60}""");

        Assert.Equal(error, ToolGrounding.Check(call, history, plateVerified: true)?.ErrorCode);
    }

    [Fact]
    public void Times_said_in_earlier_messages_count()
    {
        var history = new List<LlmMessage>
        {
            LlmMessage.ToolResultFor(Call("get_parking_lots", "{}"), Payload("""{"data":{"lots":[{"lot_id":2}]}}""")),
            LlmMessage.User("mai 3 giờ chiều mình tới bãi B"),
            LlmMessage.Assistant("Bạn gửi bao lâu?"),
            LlmMessage.User("2 tiếng"),
        };

        Assert.Null(ToolGrounding.Check(Call("prepare_reservation", """{"lot_id":2}"""), history, plateVerified: true));
    }

    private static LlmToolCall Call(string name, string json) => new("c1", name, JsonNode.Parse(json)!.AsObject());

    private static JsonObject Payload(string json) => JsonNode.Parse(json)!.AsObject();
}
