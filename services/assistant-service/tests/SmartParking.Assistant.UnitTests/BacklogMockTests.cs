using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Mock Backend per proposals B2/B3/B5 (docs/integration/ai-backend-api.md).</summary>
public class BacklogMockTests
{
    private readonly MockParkingBackendClient _backend =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    [Fact]
    public async Task Floor_availability_adds_up_to_the_lot_totals()
    {
        foreach (var lot in await _backend.GetParkingLotsAsync(CancellationToken.None))
        {
            Assert.Equal(Math.Max(0, lot.AvailableSpots), lot.Floors.Sum(f => f.AvailableSpots));
            Assert.Equal(lot.TotalCapacity, lot.Floors.Sum(f => f.TotalSpots));
        }
    }

    [Fact]
    public async Task Monthly_plans_stay_within_thirty_percent_of_capacity()
    {
        var lots = await _backend.GetParkingLotsAsync(CancellationToken.None);

        Assert.Contains(lots, l => l.MonthlyPlans.Count > 0);
        Assert.All(lots, l => Assert.True(l.MonthlyPlans.Sum(p => p.Remaining) <= l.TotalCapacity * 30 / 100));
        Assert.All(lots.Where(l => l.HourlyRate == 0), l => Assert.Empty(l.MonthlyPlans));
    }

    [Fact]
    public async Task Lot_detail_shows_floors_but_lot_lists_do_not()
    {
        var tool = new GetParkingLotsTool(_backend, Options.Create(new AssistantOptions()));

        var detail = (await tool.InvokeAsync(Args("""{"lot_id":1}"""), Context(), CancellationToken.None)).ToModelPayload();
        var list = (await tool.InvokeAsync(Args("""{"area_keyword":"Thủ Đức"}"""), Context(), CancellationToken.None)).ToModelPayload();

        Assert.NotNull(detail["data"]!["lots"]![0]!["floors"]);
        Assert.Null(list["data"]!["lots"]![0]!["floors"]);
    }

    [Fact]
    public async Task Unpaid_debt_blocks_new_reservations()
    {
        var lot = (await _backend.GetParkingLotsAsync(CancellationToken.None))
            .First(l => l.AcceptsCars && l.AvailableSpots > 0 && l.OperatingHours == "24/7");
        var start = DateTimeOffset.Now.Date.AddDays(1).AddHours(10);

        var result = await _backend.ValidateReservationAsync("user003",
            new ReservationRequest(lot.Id, "30G-888.88", new DateTimeOffset(start, DateTimeOffset.Now.Offset), 60), CancellationToken.None);

        Assert.Equal("ACCOUNT_LOCKED_UNPAID", result.ErrorCode);
        Assert.Contains("45.000", result.ErrorMessage);
    }

    private static ToolArguments Args(string json) => new((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)!);

    private static ToolContext Context() => new()
    {
        ConversationId = "test", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15)
    };
}
