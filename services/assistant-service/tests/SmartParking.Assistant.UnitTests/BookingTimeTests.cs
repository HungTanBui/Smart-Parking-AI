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
    [InlineData("tối 8h, gửi 2 tiếng", 20 * 60, false)]          // part of day before the number (review 28/11)
    [InlineData("sáng mai 8h đặt chỗ", 8 * 60, false)]
    [InlineData("chiều nay 3 giờ", 15 * 60, false)]
    [InlineData("đặt cho tôi 8h sáng", 8 * 60, false)]           // "tôi" (I) is not "tới"
    [InlineData("2 giờ chiều mai, ra lúc 5 giờ chiều", 14 * 60, false)]   // "ra lúc" is the end
    [InlineData("3 giờ", 3 * 60, true)]
    [InlineData("đặt cho tôi 8h", 8 * 60, true)]
    [InlineData("7h tới", 7 * 60, true)]
    [InlineData("7h toi", 7 * 60, true)]
    public void Reads_the_start_clock(string message, int minutes, bool ambiguous) =>
        Assert.Equal(new ClockMention.Clock(minutes, ambiguous), ClockMention.Find(message));

    [Theory]
    [InlineData("gửi 3 giờ hết bao nhiêu")]   // a stay, not a clock
    [InlineData("gửi 2 tiếng")]
    [InlineData("lúc 8h hay 10h sáng")]       // two different starts → no guess
    [InlineData("bãi Tao Đàn còn chỗ không")]
    [InlineData("đặt chỗ 3 hôm nữa")]   // "3 h…" is not a clock (review 28/11)
    [InlineData("đỗ ở tầng 2 hầm B")]
    [InlineData("ra lúc 11h trưa")]     // an end only
    [InlineData("đến 5 giờ chiều")]
    public void No_start_clock(string message) => Assert.Null(ClockMention.Find(message));

    [Theory]
    [InlineData("ra lúc 11h trưa", 11 * 60)]
    [InlineData("8h sáng đến 11h trưa", 11 * 60)]
    [InlineData("từ 8h tới 10h30 sáng", 10 * 60 + 30)]
    public void Reads_the_end_clock(string message, int minutes) => Assert.Equal(minutes, ClockMention.FindEnd(message)?.Minutes);

    [Fact]
    public void Now_replaces_an_earlier_clock() =>
        Assert.Null(ClockMention.FromConversation(["8h tối nay bãi A còn chỗ không", "thôi đặt ngay bây giờ, gửi 2 tiếng"]));

    [Fact]
    public void Unaccented_toi_nay_before_the_number_is_the_evening() =>
        Assert.Equal(new ClockMention.Clock(20 * 60, false), ClockMention.Find("toi nay 8h"));

    [Fact]
    public void A_bare_part_of_day_reply_settles_an_ambiguous_clock() =>
        Assert.Equal(new ClockMention.Clock(15 * 60, false), ClockMention.FromConversation(["đặt chỗ 3 giờ mai, 2 tiếng", "chiều"]));

    [Theory]
    [InlineData("đặt chỗ bãi B", ToolGrounding.StartTimeNotStated)]
    [InlineData("đặt bãi B 2 tiếng", ToolGrounding.StartTimeNotStated)]
    [InlineData("đặt bãi B 3 giờ chiều mai", ToolGrounding.DurationNotStated)]
    [InlineData("đặt bãi B 3 giờ mai 2 tiếng", ToolGrounding.AmbiguousClock)]
    [InlineData("đặt bãi B 3 giờ chiều mai 2 tiếng", null)]
    [InlineData("đặt bãi B từ 8h đến 11h sáng mai", null)]
    [InlineData("đặt bãi Tao Đàn từ 8h đến 11h sáng mai cho xe 51K-123.45", null)]   // live run 28/11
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

    [Theory]
    [InlineData(new[] { "đặt chỗ bãi B lúc 8h sáng mai", "ra lúc 11h trưa" }, null)]            // review 28/11: end answers "bao lâu?"
    [InlineData(new[] { "đặt bãi B tối 8h, gửi 2 tiếng" }, null)]
    [InlineData(new[] { "đặt bãi B 3 giờ mai, 2 tiếng", "ok đặt đi" }, ToolGrounding.AmbiguousClock)]   // cannot slip past
    [InlineData(new[] { "đặt bãi B 3 giờ mai, 2 tiếng", "chiều" }, null)]
    [InlineData(new[] { "đặt bãi B 3 hôm nữa, 2 tiếng" }, ToolGrounding.StartTimeNotStated)]
    [InlineData(new[] { "đặt bãi B 7h sáng mai, gửi cả ngày" }, null)]
    public void Conversation_settles_the_times(string[] messages, string? error)
    {
        var history = new List<LlmMessage>
        {
            LlmMessage.ToolResultFor(Call("get_parking_lots", "{}"), Payload("""{"data":{"lots":[{"lot_id":2}]}}""")),
        };
        history.AddRange(messages.Select(LlmMessage.User));

        Assert.Equal(error, ToolGrounding.Check(Call("prepare_reservation", """{"lot_id":2}"""), history, plateVerified: true)?.ErrorCode);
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
