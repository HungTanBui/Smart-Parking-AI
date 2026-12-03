using System.Text.Json.Nodes;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

public class ToolGroundingTests
{
    [Fact]
    public void Blocks_guessed_lot_id_even_if_the_lot_exists()
    {
        // v3 called prepare_reservation(lot_id=2) straight away for "Hoàng Quân 2" – lot #2 exists, so the Backend raised no error.
        var history = new List<LlmMessage> { LlmMessage.User("sáng mai 8 giờ tôi cần chỗ ở Hoàng Quân 2 cho xe 51K-123.45") };

        var error = ToolGrounding.Check(Call("prepare_reservation", """{"lot_id":2,"plate_number":"51K-123.45"}"""), history);

        Assert.Equal("LOT_NOT_LOOKED_UP", error?.ErrorCode);
        Assert.Contains("get_parking_lots", error!.NextStep);
        Assert.False(ReplyGuard.LeaksInternals(error.ErrorMessage!));   // v3 reads the message verbatim to the user
    }

    [Fact]
    public void Allows_lot_id_returned_by_an_earlier_lookup_in_any_turn()
    {
        var lookup = Call("get_parking_lots", """{"area_keyword":"Hoàng Quân 2"}""");
        var history = new List<LlmMessage>
        {
            LlmMessage.User("bãi Hoàng Quân 2 còn chỗ không"),
            LlmMessage.ToolResultFor(lookup, Payload("""{"status":"ok","data":{"lots":[{"lot_id":6,"name":"Hoàng Quân 2"}]}}""")),
            LlmMessage.Assistant("Còn 12 chỗ."),
            LlmMessage.User("đặt cho xe 51K-123.45 lúc 8 giờ sáng mai, 2 tiếng"),
        };

        Assert.Null(ToolGrounding.Check(Call("prepare_reservation", """{"lot_id":6,"plate_number":"51K-123.45"}"""), history));
        Assert.Null(ToolGrounding.Check(Call("start_navigation", """{"lot_id":"6"}"""), history));
        Assert.Equal("LOT_NOT_LOOKED_UP", ToolGrounding.Check(Call("estimate_parking_fee", """{"lot_id":7}"""), history)?.ErrorCode);
    }

    [Fact]
    public void Blocks_plate_the_user_never_mentioned_and_does_not_own()
    {
        // hard-which-car / hard-brand-to-plate: the model made up a plate instead of asking which car.
        var history = new List<LlmMessage>
        {
            LlmMessage.User("giữ chỗ ở An Khang 9 giờ sáng mai"),
            LlmMessage.ToolResultFor(Call("get_parking_lots", "{}"), Payload("""{"data":{"lots":[{"lot_id":7}]}}""")),
        };

        var error = ToolGrounding.Check(Call("prepare_reservation", """{"lot_id":7,"plate_number":"51F-654.32"}"""), history);

        Assert.Equal("PLATE_NOT_VERIFIED", error?.ErrorCode);
        Assert.Contains("get_my_vehicles", error!.NextStep);
        Assert.False(ReplyGuard.LeaksInternals(error.ErrorMessage!));
        Assert.DoesNotContain("654", error.ErrorMessage!);
        Assert.DoesNotContain("654", error.NextStep!);
    }

    [Fact]
    public void Accepts_plate_from_vehicle_list_regardless_of_formatting()
    {
        var history = new List<LlmMessage>
        {
            LlmMessage.User("đặt An Khang cho chiếc VinFast lúc 8 giờ sáng mai, 2 tiếng"),
            LlmMessage.ToolResultFor(Call("get_parking_lots", "{}"), Payload("""{"data":{"lots":[{"lot_id":7}]}}""")),
            LlmMessage.ToolResultFor(Call("get_my_vehicles", "{}"), Payload("""{"data":{"vehicles":[{"plate_number":"51K-123.45","brand":"VinFast"}]}}""")),
        };

        Assert.Null(ToolGrounding.Check(Call("prepare_reservation", """{"lot_id":7,"plate_number":"51k 12345"}"""), history));
    }

    [Fact]
    public void Read_only_lookups_are_never_blocked()
    {
        Assert.Null(ToolGrounding.Check(Call("get_parking_lots", """{"lot_id":99}"""), []));
        Assert.Null(ToolGrounding.Check(Call("get_my_vehicles", "{}"), []));
    }

    private static LlmToolCall Call(string name, string args) => new("call-1", name, (JsonObject)JsonNode.Parse(args)!);

    private static JsonObject Payload(string json) => (JsonObject)JsonNode.Parse(json)!;
}
