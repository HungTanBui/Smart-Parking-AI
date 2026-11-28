using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Plan 27/11 GĐ 5: plans compared with Backend numbers and code arithmetic.</summary>
public class PlanComparisonTests
{
    private static readonly MockParkingBackendClient Backend =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    [Theory]
    [InlineData("(45000*22)-1000000", "-10.000")]
    [InlineData("45.000 × 22 + 30.000 × 8", "1.230.000")]
    [InlineData("1000000 / 4", "250.000")]
    [InlineData("45,000*22", "990.000")]   // review 28/11: was 990
    public void Calculates_arithmetic(string expression, string expected) =>
        Assert.Equal(expected, CalculateTool.Evaluate(expression)!.Value.ToString("#,0.##", System.Globalization.CultureInfo.GetCultureInfo("vi-VN")));

    [Theory]
    [InlineData("System.IO.File.Delete(\"x\")")]
    [InlineData("1/0")]
    [InlineData("(1+2")]
    [InlineData("")]
    public void Refuses_anything_but_arithmetic(string expression) => Assert.Null(CalculateTool.Evaluate(expression));

    [Fact]
    public async Task Asks_for_the_daily_hours_first()
    {
        var result = await new CompareParkingPlansTool(Backend).InvokeAsync(
            new ToolArguments(new JsonObject { ["lot_id"] = 1, ["weeks"] = 2 }), Context(), CancellationToken.None);

        Assert.Equal(CompareParkingPlansTool.DailyHoursNeeded, result.ErrorCode);
    }

    [Fact]
    public async Task Ranks_per_day_against_the_monthly_pass_with_the_sums_written_out()
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "random"));
        var args = new JsonObject { ["lot_id"] = lot.Id, ["days"] = 30, ["daily_start"] = "07:30", ["daily_end"] = "17:30" };

        var result = await new CompareParkingPlansTool(Backend).InvokeAsync(new ToolArguments(args), Context(), CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        var json = JsonSerializer.Serialize(result.Data, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains("ngày thường ×", json);
        Assert.Contains("Vé tháng chỗ ngẫu nhiên", json);
        Assert.Contains("rẻ nhất, ít hơn", json);
    }

    [Theory]
    [InlineData("tôi gửi 2 tuần ở bãi #1 hết bao nhiêu", "weeks", 2)]
    [InlineData("mỗi ngày đi làm gửi ở bãi #1 thì sao", "days", 30)]   // "mỗi ngày" makes it regular
    public async Task A_regular_stay_is_compared_not_priced_once(string message, string unit, int count)
    {
        var outcome = await new ToolCallRepair(Backend).RepairAsync(
            new LlmToolCall("c1", "estimate_parking_fee", new JsonObject { ["lot_id"] = 1, ["duration_minutes"] = 600 }),
            [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal("compare_parking_plans", outcome.Call.Name);
        Assert.Equal(count, new ToolArguments(outcome.Call.Arguments).GetInt(unit));
    }

    [Theory]
    [InlineData("gửi 3 tiếng chiều nay")]
    [InlineData("đi làm về ghé gửi 2 tiếng giá bao nhiêu")]   // review 28/11
    public void One_stay_is_not_a_regular_stay(string message) => Assert.Null(ToolCallRepair.RegularStay(message));

    [Fact]
    public async Task A_weekend_only_span_does_not_crash()   // review 28/11
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "random"));
        var friday = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(7));
        var args = new JsonObject { ["lot_id"] = lot.Id, ["days"] = 2, ["daily_start"] = "08:00", ["daily_end"] = "10:00" };

        var result = await new CompareParkingPlansTool(Backend).InvokeAsync(new ToolArguments(args), Context("so sánh giúp", friday), CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
    }

    private static ToolContext Context(string message = "so sánh giúp", DateTimeOffset? now = null) => new()
    {
        ConversationId = "c1", UserId = "user001", UserMessage = message, Now = now ?? DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
    };
}
