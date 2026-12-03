using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>"Bãi xe Nguyễn Huệ": the Backend's own lot, priced as the frontend lot page lists it.</summary>
public class NguyenHueLotTests
{
    private static readonly TimeSpan Vn = TimeSpan.FromHours(7);
    private static readonly DateTimeOffset Sunday10 = new(2026, 10, 18, 10, 0, 0, Vn);
    private static readonly DateTimeOffset Monday = new(2026, 10, 19, 0, 0, 0, Vn);

    [Theory]
    [InlineData(10, 0)]                    // under 15 minutes: free
    [InlineData(90, 30_000)]               // first 90 minutes
    [InlineData(180, 50_000)]              // 90' + 2 started hours
    [InlineData(25 * 60, 260_000 + 4_000 + 75_000)]   // 24 h hourly ticket (Mon 06:30–09:30 partly peak) + one 12 h long-stay block
    public void Hourly_ticket_follows_the_lot_price_list(int minutes, int expected)
    {
        var quote = NguyenHueLot.Calculate(NguyenHueLot.Create(), Sunday10, minutes);

        Assert.Equal(expected, quote.Amount);
    }

    [Theory]
    [InlineData(7, 0, 90, 36_000)]     // all 90 minutes in the 07–09 peak: +20%
    [InlineData(8, 30, 120, 42_000)]   // 30 of the first 90 minutes in the peak: +2.000đ; 10:00–10:30 off-peak
    public void Peak_surcharge_applies_only_to_the_part_of_the_stay_in_the_peak_window(int hour, int minute, int minutes, int expected)
    {
        var quote = NguyenHueLot.Calculate(NguyenHueLot.Create(), Monday.AddHours(hour).AddMinutes(minute), minutes);

        Assert.Equal(expected, quote.Amount);
    }

    [Fact]
    public void Under_fifteen_percent_free_spots_adds_thirty_percent()
    {
        var lot = NguyenHueLot.Create();
        lot.AvailableSpots = 50;   // < 15% of 401

        Assert.Equal(39_000, NguyenHueLot.Calculate(lot, Sunday10, 90).Amount);
    }

    [Fact]
    public void Unknown_spot_count_warns_about_the_possible_surcharge_instead_of_guessing()
    {
        var lot = NguyenHueLot.Create();
        lot.SpotsUnknown = true;

        var quote = NguyenHueLot.Calculate(lot, Sunday10, 90);

        Assert.Equal(30_000, quote.Amount);
        Assert.Contains(quote.Breakdown, b => b.StartsWith("Chưa lấy được số chỗ trống"));
    }

    [Fact]
    public async Task The_lot_is_found_by_name_and_its_details_carry_price_list_rules_and_monthly_pass()
    {
        // Arrange
        var backend = new MockParkingBackendClient(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);
        var tool = new GetParkingLotsTool(backend, Options.Create(new AssistantOptions { ExtendedTools = true }));
        var context = new ToolContext { ConversationId = "t", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15) };

        // Act
        var byName = (await tool.InvokeAsync(new ToolArguments(new JsonObject { ["area_keyword"] = "Bãi xe Nguyễn Huệ" }), context, CancellationToken.None))
            .ToModelPayload()["data"]!;
        var details = (await tool.InvokeAsync(new ToolArguments(new JsonObject { ["lot_id"] = NguyenHueLot.Id }), context, CancellationToken.None))
            .ToModelPayload()["data"]!;

        // Assert: the same-named mock place in Nội Bài is gone, so the name finds exactly this lot – with its details
        Assert.Equal(NguyenHueLot.Id, Assert.Single(byName["lots"]!.AsArray())!["lot_id"]!.GetValue<int>());
        var lot = Assert.Single(details["lots"]!.AsArray())!;
        Assert.Equal(lot.ToJsonString(), byName["lots"]![0]!.ToJsonString());
        Assert.Contains("30.000đ cho 90 phút đầu", lot["hourly_rate"]!.GetValue<string>());
        Assert.Contains("10 km/h", lot["rules"]!.GetValue<string>());
        Assert.Contains("1.600.000", lot["monthly_plans"]![0]!["price"]!.GetValue<string>());
    }
}
