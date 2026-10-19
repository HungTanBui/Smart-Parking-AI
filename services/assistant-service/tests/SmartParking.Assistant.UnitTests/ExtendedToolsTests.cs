using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Tools/parameters for model v6 (Assistant:ExtendedTools): lot sorting/filters, monthly passes – debt – receipts.</summary>
public class ExtendedToolsTests
{
    private static readonly MockParkingBackendClient Backend =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static IOptions<AssistantOptions> Opt(bool extended) => Options.Create(new AssistantOptions { ExtendedTools = extended });

    [Fact]
    public void Switched_off_keeps_the_exact_schema_v3_was_trained_on()
    {
        Assert.Equal(["lot_id", "area_keyword", "only_available"], ParamNames(new GetParkingLotsTool(Backend, Opt(false))));
        Assert.Equal(["radius_km", "only_available", "require_ev_charging", "require_covered", "min_available_spots", "max_hourly_rate"],
            ParamNames(new SearchNearbyParkingLotsTool(Backend, Opt(false))));
        Assert.False(new GetMyAccountTool(Backend, Opt(false)).IsEnabled);
    }

    [Fact]
    public void Switched_on_adds_sorting_filters_and_the_account_tool()
    {
        Assert.Contains("sort_by", ParamNames(new GetParkingLotsTool(Backend, Opt(true))));
        Assert.Contains("open_now", ParamNames(new SearchNearbyParkingLotsTool(Backend, Opt(true))));
        Assert.True(new GetMyAccountTool(Backend, Opt(true)).IsEnabled);
    }

    [Fact]
    public async Task Cheapest_in_an_area_is_picked_from_every_lot_not_the_first_ten()
    {
        var tool = new GetParkingLotsTool(Backend, Opt(true));
        var area = (await Backend.GetParkingLotsAsync(CancellationToken.None))
            .Where(l => l.Area?.Contains("TP.HCM") == true && l.IsBookableForCars).ToList();

        var result = await tool.InvokeAsync(Args("""{"area_keyword":"TP.HCM","only_available":true,"sort_by":"price"}"""), Context(null), CancellationToken.None);

        Assert.True(area.Count > 10);
        var first = result.ToModelPayload()["data"]!["lots"]![0]!["lot_id"]!.GetValue<int>();
        Assert.Equal(area.Min(l => l.HourlyRate), area.Single(l => l.Id == first).HourlyRate);
    }

    [Fact]
    public async Task Open_now_filter_drops_closed_lots()
    {
        var tool = new SearchNearbyParkingLotsTool(Backend, Opt(true));

        var result = await tool.InvokeAsync(Args("""{"open_now":true,"radius_km":20}"""), Context(new GeoPoint(10.8411, 106.8098)), CancellationToken.None);

        Assert.All(result.ToModelPayload()["data"]!["lots"]!.AsArray(), l => Assert.True(l!["is_open_now"]!.GetValue<bool>()));
    }

    [Theory]
    [InlineData("user001", "còn hạn", false)]    // random-spot monthly pass with 12 days left
    [InlineData("user002", "hết hạn", false)]    // fixed-spot monthly pass expired 2 days ago
    [InlineData("user003", null, true)]          // no monthly pass, owes 45.000đ → reservations locked
    public async Task Account_shows_subscription_status_and_unpaid_debt(string user, string? subscription, bool locked)
    {
        var data = (await new GetMyAccountTool(Backend, Opt(true)).InvokeAsync(Args("{}"), Context(null, user), CancellationToken.None))
            .ToModelPayload()["data"]!;

        Assert.Equal(subscription, data["subscriptions"]!.AsArray().FirstOrDefault()?["status"]?.GetValue<string>());
        Assert.Equal(locked, data["booking_locked"]!.GetValue<bool>());
        if (locked) Assert.Contains("45.000", data["total_outstanding"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_landmark_returns_lots_around_it_with_distances_from_it()
    {
        var data = (await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(
            Args("""{"area_keyword":"ký túc xá khu B"}"""), Context(null), CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Equal("KTX khu B ĐHQG-HCM", data["landmark"]!.GetValue<string>());
        var lots = data["lots"]!.AsArray();
        Assert.NotEmpty(lots);
        Assert.All(lots, l => Assert.True(l!["distance_km"]!.GetValue<double>() <= 5));
    }

    [Theory]
    [InlineData("gần F-Town 1", "FPT Software F-Town 1")]   // hand-picked
    [InlineData("hồ Hoàn Kiếm", "Hồ Hoàn Kiếm")]              // generated from OpenStreetMap
    public async Task A_place_from_the_landmark_directory_returns_lots_around_it(string keyword, string landmark)
    {
        // Arrange
        var args = Args($$"""{"area_keyword":"{{keyword}}"}""");

        // Act
        var data = (await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(args, Context(null), CancellationToken.None))
            .ToModelPayload()["data"]!;

        // Assert
        Assert.Equal(landmark, data["landmark"]!.GetValue<string>());
        Assert.All(data["lots"]!.AsArray(), l => Assert.True(l!["distance_km"]!.GetValue<double>() <= 5));
    }

    [Theory]
    [InlineData("bệnh viện Chợ Rẫy")]
    [InlineData("Chợ Rẫy")]
    public async Task A_place_a_lot_is_named_after_still_searches_around_the_place_not_the_users_gps(string keyword)
    {
        // Arrange: "Bãi giữ xe gần BV Chợ Rẫy" exists, and the user is in Hà Nội
        var args = Args($$"""{"area_keyword":"{{keyword}}"}""");

        // Act
        var result = await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(args, Context(new GeoPoint(21.0288, 105.8525)), CancellationToken.None);
        var data = result.ToModelPayload()["data"]!;

        // Assert
        Assert.Equal("Bệnh viện Chợ Rẫy", data["landmark"]!.GetValue<string>());
        var lots = data["lots"]!.AsArray();
        Assert.True(lots.Count > 1);
        Assert.All(lots, l => Assert.True(l!["distance_km"]!.GetValue<double>() <= 5));
        Assert.Equal(lots.Count, result.Actions.Count);   // one "Chỉ đường" button per lot listed, motorbike-only lots included
    }

    [Theory]
    [InlineData("Saigon Centre", 4)]   // scenario lot: full
    [InlineData("Landmark 81", 5)]
    [InlineData("Tao Đàn", 3)]         // scenario lot: not open 24/7
    public async Task A_place_with_its_own_lot_returns_that_lot_not_the_lots_around_it(string keyword, int lotId)
    {
        var data = (await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(
            Args($$"""{"area_keyword":"{{keyword}}"}"""), Context(null), CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Null(data["landmark"]);
        Assert.Contains(data["lots"]!.AsArray(), l => l!["lot_id"]!.GetValue<int>() == lotId);
    }

    [Fact]
    public async Task A_district_that_is_also_a_landmark_stays_an_area_search()
    {
        var data = (await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(
            Args("""{"area_keyword":"Thủ Đức"}"""), Context(null), CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Null(data["landmark"]);
        Assert.All(data["lots"]!.AsArray(), l => Assert.Contains("Thủ Đức", l!["area"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("ký túc xá", 12)]   // "Nhà Xe KTX"
    [InlineData("ktx", 12)]
    public async Task Abbreviations_match_the_long_form(string keyword, int lotId)
    {
        var data = (await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(
            Args($$"""{"area_keyword":"{{keyword}}"}"""), Context(null), CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Contains(data["lots"]!.AsArray(), l => l!["lot_id"]!.GetValue<int>() == lotId);
    }

    [Fact]
    public async Task An_unknown_place_asks_for_location_or_district()
    {
        var data = (await new GetParkingLotsTool(Backend, Opt(true)).InvokeAsync(
            Args("""{"area_keyword":"nhà bà ngoại tui"}"""), Context(null), CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Equal(0, data["total"]!.GetValue<int>());
        Assert.Contains("bật định vị", data["note"]!.GetValue<string>());
    }

    [Fact]
    public void Abbreviate_prefers_the_longest_form() =>
        Assert.Equal("ktx dhqg va dh bk", TextSearch.Abbreviate(TextSearch.Fold("Ký túc xá Đại học Quốc gia và Đại học BK")));

    private static string[] ParamNames(AssistantTool tool) => tool.Parameters!["properties"]!.AsObject().Select(p => p.Key).ToArray();

    private static ToolArguments Args(string json) => new((JsonObject)JsonNode.Parse(json)!);

    private static ToolContext Context(GeoPoint? location, string? user = null) => new()
    {
        ConversationId = "test", UserId = user, Location = location, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15)
    };
}
