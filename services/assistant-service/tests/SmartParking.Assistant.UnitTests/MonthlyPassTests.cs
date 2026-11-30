using SmartParking.Assistant.Domain.ValueObjects;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Plan 27/11 GĐ 4: "gửi 6 tháng" is a monthly pass quoted by the Backend, never hours multiplied by the model.</summary>
public class MonthlyPassTests
{
    private static readonly MockParkingBackendClient Backend =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    [Theory]
    [InlineData("tôi muốn gửi 6 tháng ở bãi B", 6)]
    [InlineData("toi muon gui 6 thang", 6)]
    [InlineData("gửi sáu tháng", 6)]
    [InlineData("gửi nửa năm", 6)]
    [InlineData("gửi 1 năm", 12)]
    [InlineData("vé tháng bãi này bao nhiêu", 1)]
    [InlineData("gửi 18 tháng", 18)]
    public void Reads_months(string message, int months) => Assert.Equal(months, MonthMention.Find(message));

    [Theory]
    [InlineData("đặt chỗ ngày 6 tháng 12")]   // a date
    [InlineData("tháng 12 có giảm giá không")]   // a calendar month
    [InlineData("gửi 2 tiếng")]
    [InlineData("đặt chỗ ngày 5/2 năm nay")]   // review 28/11: was 24 months
    [InlineData("tháng 2 năm sau")]
    public void No_months(string message) => Assert.Null(MonthMention.Find(message));

    [Fact]
    public async Task Owning_a_monthly_pass_elsewhere_keeps_an_hourly_booking()   // review 28/11
    {
        const string message = "mình có vé tháng ở bãi A rồi, đặt bãi #1 2 tiếng chiều nay";
        var call = new LlmToolCall("c1", "prepare_reservation", new JsonObject { ["lot_id"] = 1, ["duration_minutes"] = 120 });

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal("prepare_reservation", outcome.Call.Name);
    }

    [Theory]
    [InlineData(6, "Random", null)]
    [InlineData(12, "Fixed", null)]
    [InlineData(18, "Random", GetMonthlyPassQuoteTool.TooManyMonths)]
    [InlineData(6, null, GetMonthlyPassQuoteTool.PlanTypeNeeded)]
    public async Task Quotes_the_monthly_pass(int months, string? plan, string? error)
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "random") && l.MonthlyPlans.Any(p => p.Type == "reserved_24_7"));
        var args = new JsonObject { ["lot_id"] = lot.Id, ["months"] = months };
        if (plan is not null) args["plan_type"] = plan;

        var result = await new GetMonthlyPassQuoteTool(Backend).InvokeAsync(new ToolArguments(args), Context("bao nhiêu"), CancellationToken.None);

        Assert.Equal(error, result.ErrorCode);
        if (error is null)
        {
            var fee = (long)lot.MonthlyPlans.First(p => p.Type == (plan == "Fixed" ? "reserved_24_7" : "random")).PricePerMonth;
            Assert.Contains($"{months} tháng × {Money.Format(fee)} = {Money.Format(fee * months)}", JsonSerializerText(result));
        }
    }

    [Theory]
    [InlineData("tôi muốn gửi 6 tháng ở bãi #1", "prepare_reservation")]
    [InlineData("gui nua nam o bai #1 het bao nhieu", "estimate_parking_fee")]
    public async Task An_hourly_call_for_months_becomes_a_monthly_quote(string message, string tool)
    {
        var call = new LlmToolCall("c1", tool, new JsonObject { ["lot_id"] = 1, ["duration_minutes"] = 60 });

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None);

        Assert.Equal("get_monthly_pass_quote", outcome.Call.Name);
        Assert.Equal(6, new ToolArguments(outcome.Call.Arguments).GetInt("months"));
        Assert.Equal(1, new ToolArguments(outcome.Call.Arguments).GetInt("lot_id"));
    }

    [Fact]
    public async Task A_monthly_pass_is_only_a_draft_until_confirmed()
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "random"));
        var args = new JsonObject { ["lot_id"] = lot.Id, ["months"] = 6, ["plan_type"] = "Random", ["plate_number"] = "51K-123.45" };

        var result = await new PrepareMonthlyPassTool(Backend).InvokeAsync(new ToolArguments(args), Context("đăng ký 6 tháng"), CancellationToken.None);

        var pending = Assert.IsType<PendingAction>(result.PendingAction);
        Assert.Equal(PendingActionKind.CreateMonthlyPass, pending.Kind);
        Assert.Equal(new MonthlyPassRequest(lot.Id, "Random", "51K-123.45", pending.MonthlyPass!.StartDate, 6), pending.MonthlyPass);
        Assert.Contains("6 × ", pending.Summary);
    }

    [Fact]
    public async Task A_monthly_pass_for_an_unknown_plate_asks_which_car()
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "random"));
        var args = new JsonObject { ["lot_id"] = lot.Id, ["months"] = 6, ["plan_type"] = "Random", ["plate_number"] = "99Z-999.99" };

        var result = await new PrepareMonthlyPassTool(Backend).InvokeAsync(new ToolArguments(args), Context("đăng ký 6 tháng"), CancellationToken.None);

        Assert.Equal("VEHICLE_CHOICE_NEEDED", result.ErrorCode);
    }

    private static string JsonSerializerText(ToolResult result) => System.Text.Json.JsonSerializer.Serialize(result.Data, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static ToolContext Context(string message) => new()
    {
        ConversationId = "c1", UserId = "user001", UserMessage = message, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
    };
}
