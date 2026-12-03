using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Car location comes from parking-area cameras (vision-service → Backend), with a wrong-spot warning.</summary>
public class FindMyCarTests
{
    private readonly FindMyCarTool _tool =
        new(new MockParkingBackendClient(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance));

    [Fact]
    public async Task Reports_where_the_camera_sees_the_car_and_warns_about_a_wrong_spot()
    {
        var session = await FirstSession("user002");   // 51F-654.32: reserved AK-08, camera sees it at AK-11 (WrongVehicle)

        Assert.Equal("AK-11", session["slot_code"]?.GetValue<string>());
        Assert.Equal("AK-08", session["assigned_slot_code"]?.GetValue<string>());
        Assert.Contains("dời xe", session["spot_warning"]?.GetValue<string>());
    }

    [Fact]
    public async Task No_warning_when_the_car_is_in_its_own_spot()
    {
        var session = await FirstSession("user001");   // 51K-123.45: camera confirms the right spot B1-A02

        Assert.Equal("B1-A02", session["slot_code"]?.GetValue<string>());
        Assert.Null(session["assigned_slot_code"]);
        Assert.Null(session["spot_warning"]);
        Assert.StartsWith("camera AI", session["located_by"]?.GetValue<string>());
    }

    private async Task<JsonNode> FirstSession(string userId)
    {
        var result = await _tool.InvokeAsync(new ToolArguments(null), new ToolContext
        {
            ConversationId = "test", UserId = userId, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15)
        }, CancellationToken.None);
        return result.ToModelPayload()["data"]!["sessions"]![0]!;
    }
}
