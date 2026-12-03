using SmartParking.Assistant.Domain.ValueObjects;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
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

    [Fact]
    public async Task Monthly_pass_slots_fill_missing_args_and_ground_lot()
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "reserved_24_7"));
        var slots = new TaskSlots
        {
            Flow = TaskFlow.MonthlyPass,
            Turn = 3,
            LotId = new Slot<int>(lot.Id, SlotSource.User, 1),
            Months = new Slot<int>(3, SlotSource.User, 1),
            PlanType = new Slot<string>("Fixed", SlotSource.User, 2)
        };
        const string message = "đăng ký luôn";
        var history = new List<LlmMessage> { LlmMessage.User(message) };
        var call = new LlmToolCall("c1", "prepare_monthly_pass", new JsonObject());

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, history, Context(message), CancellationToken.None, slots);

        Assert.Null(outcome.Reject);
        var args = new ToolArguments(outcome.Call.Arguments);
        Assert.Equal(lot.Id, args.GetInt("lot_id"));
        Assert.Equal(3, args.GetInt("months"));
        Assert.Equal("Fixed", args.GetString("plan_type"));
        Assert.Contains(lot.Id, outcome.GroundedLotIds);
        Assert.Null(ToolGrounding.Check(outcome.Call, history, outcome.GroundedLotIds, outcome.PlateVerified));
    }

    [Fact]
    public async Task User_slots_overwrite_differing_monthly_pass_model_args()
    {
        var lots = (await Backend.GetParkingLotsAsync(CancellationToken.None)).Where(l => l.MonthlyPlans.Any()).Take(2).ToList();
        var lot = lots[0];
        var other = lots[1];
        var slots = new TaskSlots
        {
            Flow = TaskFlow.MonthlyPass,
            Turn = 3,
            LotId = new Slot<int>(lot.Id, SlotSource.User, 1),
            Months = new Slot<int>(3, SlotSource.User, 1),
            PlanType = new Slot<string>("Fixed", SlotSource.User, 2)
        };
        const string message = "đăng ký luôn";
        var call = new LlmToolCall("c1", "prepare_monthly_pass", new JsonObject { ["lot_id"] = other.Id, ["months"] = 1, ["plan_type"] = "Random" });

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None, slots);

        Assert.Null(outcome.Reject);
        var args = new ToolArguments(outcome.Call.Arguments);
        Assert.Equal(lot.Id, args.GetInt("lot_id"));
        Assert.Equal(3, args.GetInt("months"));
        Assert.Equal("Fixed", args.GetString("plan_type"));
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(null, 3)]
    public async Task Model_sourced_monthly_pass_slot_only_fills_when_missing(int? modelMonths, int expectedMonths)
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First();
        var slots = new TaskSlots
        {
            Flow = TaskFlow.MonthlyPass,
            Turn = 3,
            Months = new Slot<int>(3, SlotSource.Model, 1)
        };
        const string message = "báo giá vé tháng";
        var rawArgs = new JsonObject { ["lot_id"] = lot.Id };
        if (modelMonths is { } m) rawArgs["months"] = m;
        var call = new LlmToolCall("c1", "get_monthly_pass_quote", rawArgs);

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None, slots);

        Assert.Equal(expectedMonths, new ToolArguments(outcome.Call.Arguments).GetInt("months"));
    }

    [Fact]
    public async Task Slot_plate_fills_prepare_monthly_pass_but_not_quote()
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First();
        var slots = new TaskSlots
        {
            Flow = TaskFlow.MonthlyPass,
            Turn = 3,
            LotId = new Slot<int>(lot.Id, SlotSource.User, 1),
            Months = new Slot<int>(3, SlotSource.User, 1),
            PlanType = new Slot<string>("Fixed", SlotSource.User, 2),
            Plate = new Slot<string>("51K-123.45", SlotSource.Backend, 2)
        };
        const string message = "đăng ký luôn";

        var prepareOutcome = await new ToolCallRepair(Backend).RepairAsync(
            new LlmToolCall("c1", "prepare_monthly_pass", new JsonObject()),
            [LlmMessage.User(message)], Context(message), CancellationToken.None, slots);
        var quoteOutcome = await new ToolCallRepair(Backend).RepairAsync(
            new LlmToolCall("c2", "get_monthly_pass_quote", new JsonObject()),
            [LlmMessage.User(message)], Context(message), CancellationToken.None, slots);

        Assert.Equal("51K-123.45", new ToolArguments(prepareOutcome.Call.Arguments).GetString("plate_number"));
        Assert.Null(quoteOutcome.Call.Arguments["plate_number"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Monthly_pass_args_unchanged_without_slots_or_in_another_flow(bool useReservationFlow)
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First();
        var slots = useReservationFlow
            ? new TaskSlots
            {
                Flow = TaskFlow.Reservation,
                Turn = 3,
                LotId = new Slot<int>(lot.Id + 1, SlotSource.User, 1),
                Months = new Slot<int>(6, SlotSource.User, 1),
                PlanType = new Slot<string>("Fixed", SlotSource.User, 2)
            }
            : null;
        const string message = "báo giá vé tháng";
        var lookup = new LlmToolCall("lookup-1", "get_parking_lots", new JsonObject());
        var history = new List<LlmMessage>
        {
            LlmMessage.User(message),
            LlmMessage.ToolResultFor(lookup, new JsonObject { ["data"] = new JsonObject { ["lots"] = new JsonArray(new JsonObject { ["lot_id"] = lot.Id }) } })
        };
        var call = new LlmToolCall("c1", "get_monthly_pass_quote", new JsonObject { ["lot_id"] = lot.Id, ["months"] = 2 });

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, history, Context(message), CancellationToken.None, slots);

        Assert.Same(call, outcome.Call);
        Assert.Equal(lot.Id, new ToolArguments(outcome.Call.Arguments).GetInt("lot_id"));
        Assert.Equal(2, new ToolArguments(outcome.Call.Arguments).GetInt("months"));
        Assert.Null(outcome.Call.Arguments["plan_type"]);
        Assert.Null(outcome.Note);
    }

    [Fact]
    public async Task Slot_repair_note_never_contains_plate_value()
    {
        var lot = (await Backend.GetParkingLotsAsync(CancellationToken.None)).First();
        var slots = new TaskSlots
        {
            Flow = TaskFlow.MonthlyPass,
            Turn = 3,
            LotId = new Slot<int>(lot.Id, SlotSource.User, 1),
            Months = new Slot<int>(3, SlotSource.User, 1),
            PlanType = new Slot<string>("Fixed", SlotSource.User, 2),
            Plate = new Slot<string>("51K-123.45", SlotSource.Backend, 2)
        };
        const string message = "đăng ký luôn";
        var call = new LlmToolCall("c1", "prepare_monthly_pass", new JsonObject
        {
            ["lot_id"] = lot.Id,
            ["months"] = 3,
            ["plan_type"] = "Fixed",
            ["plate_number"] = "30A-678.90"
        });

        var outcome = await new ToolCallRepair(Backend).RepairAsync(call, [LlmMessage.User(message)], Context(message), CancellationToken.None, slots);

        Assert.Equal("51K-123.45", new ToolArguments(outcome.Call.Arguments).GetString("plate_number"));
        Assert.NotNull(outcome.Note);
        Assert.Contains("plate_number", outcome.Note);
        Assert.DoesNotContain("51K-123.45", outcome.Note);
        Assert.DoesNotContain("30A-678.90", outcome.Note);
    }

    private static string JsonSerializerText(ToolResult result) => System.Text.Json.JsonSerializer.Serialize(result.Data, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static ToolContext Context(string message) => new()
    {
        ConversationId = "c1", UserId = "user001", UserMessage = message, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
    };
}
