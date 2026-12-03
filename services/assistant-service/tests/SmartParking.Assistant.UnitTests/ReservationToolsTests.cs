using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Reservations;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

public class ReservationToolsTests
{
    private static MockParkingBackendClient NewMock() =>
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static ToolArguments Args(string json) => new((JsonObject)JsonNode.Parse(json)!);

    private static ToolContext Context(string? userId = "user001", DateTimeOffset? now = null) => new()
    {
        ConversationId = "c1",
        UserId = userId,
        Now = now ?? VietnamTime.Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };

    [Fact]
    public void Tools_declare_expected_metadata_and_schema()
    {
        var reserve = new PrepareReservationTool(NewMock());
        Assert.Equal("prepare_reservation", reserve.Name);
        Assert.True(reserve.RequiresAuthentication);
        var resProps = reserve.Parameters!["properties"]!.AsObject();
        Assert.True(resProps.ContainsKey("lot_id") && resProps.ContainsKey("plate_number") && resProps.ContainsKey("start_time") && resProps.ContainsKey("duration_minutes"));
        Assert.Equal(["lot_id", "start_time", "duration_minutes"], reserve.Parameters["required"]!.AsArray().Select(n => n!.GetValue<string>()));

        var cancel = new PrepareCancellationTool(NewMock());
        Assert.Equal("prepare_cancellation", cancel.Name);
        Assert.True(cancel.RequiresAuthentication);
        Assert.Equal(["reservation_id"], cancel.Parameters!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Theory]
    [InlineData("{}", "bãi đỗ, biển số xe, giờ bắt đầu, thời lượng")]
    [InlineData("""{"plate_number":"51K-123.45","start_time":"2030-01-01T10:00","duration_minutes":60}""", "bãi đỗ")]
    [InlineData("""{"lot_id":1,"start_time":"2030-01-01T10:00","duration_minutes":60}""", "biển số xe")]
    [InlineData("""{"lot_id":1,"plate_number":"51K-123.45","duration_minutes":60}""", "giờ bắt đầu")]
    [InlineData("""{"lot_id":1,"plate_number":"51K-123.45","start_time":"2030-01-01T10:00"}""", "thời lượng")]
    public async Task Prepare_reservation_reports_missing_fields(string json, string expectedMissing)
    {
        var tool = new PrepareReservationTool(NewMock());

        var result = await tool.InvokeAsync(Args(json), Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("MISSING_FIELDS", result.ErrorCode);
        Assert.Contains(expectedMissing, result.ErrorMessage);
    }

    [Fact]
    public async Task Prepare_reservation_missing_fields_uses_user_facing_message_and_sets_next_step()
    {
        var tool = new PrepareReservationTool(NewMock());

        var result = await tool.InvokeAsync(
            Args("""{"lot_id":1,"plate_number":"51K-123.45","start_time":"2030-01-01T10:00"}"""),
            Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("MISSING_FIELDS", result.ErrorCode);
        Assert.Contains("thời lượng", result.ErrorMessage);
        Assert.DoesNotContain("Hãy hỏi", result.ErrorMessage);
        Assert.DoesNotContain("Còn thiếu", result.ErrorMessage);
        Assert.False(string.IsNullOrWhiteSpace(result.NextStep));
    }

    [Fact]
    public async Task Prepare_reservation_requires_authenticated_user()
    {
        var tool = new PrepareReservationTool(NewMock());
        var start = VietnamTime.Now.AddDays(1).ToString("yyyy-MM-dd'T'10:00");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.InvokeAsync(Args($$"""{"lot_id":1,"plate_number":"51K-123.45","start_time":"{{start}}","duration_minutes":60}"""),
                Context(userId: null), CancellationToken.None));
    }

    [Fact]
    public async Task Prepare_reservation_propagates_backend_validation_error()
    {
        var tool = new PrepareReservationTool(NewMock());
        var start = VietnamTime.Now.AddDays(1).ToString("yyyy-MM-dd'T'10:00");

        var result = await tool.InvokeAsync(
            Args($$"""{"lot_id":4,"plate_number":"51K-123.45","start_time":"{{start}}","duration_minutes":60}"""),
            Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("LOT_FULL", result.ErrorCode);
        Assert.Null(result.PendingAction);
    }

    [Fact]
    public async Task Prepare_reservation_builds_pending_draft_with_normalized_plate_and_breakdown()
    {
        var tool = new PrepareReservationTool(NewMock());
        var now = VietnamTime.Now;
        var tomorrow = now.Date.AddDays(1).AddHours(14);
        var json = $$"""{"lot_id":1,"plate_number":"51k 12345","start_time":"{{tomorrow:yyyy-MM-dd'T'HH:mm}}","duration_minutes":120}""";

        var result = await tool.InvokeAsync(Args(json), Context(now: now), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("awaiting_user_confirmation", result.Status);
        var pending = result.PendingAction!;
        Assert.Equal(PendingActionKind.CreateReservation, pending.Kind);
        Assert.Equal("user001", pending.UserId);
        Assert.Equal(now.AddMinutes(15), pending.ExpiresAt);
        Assert.Equal("51K-123.45", pending.Reservation!.PlateNumber);
        Assert.Equal(1, pending.Reservation.LotId);
        Assert.Equal(120, pending.Reservation.DurationMinutes);
        Assert.Contains("51K-123.45", pending.Summary);

        var payload = result.ToModelPayload()["data"]!;
        Assert.Equal(pending.Summary, payload["draft_summary"]!.GetValue<string>());
        Assert.Equal(1, payload["lot"]!["lot_id"]!.GetValue<int>());
        Assert.NotEmpty(payload["fee_breakdown"]!.AsArray());
        Assert.Contains("CHƯA đặt", payload["instruction"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"reservation_id":"abc"}""")]
    public async Task Prepare_cancellation_rejects_missing_or_invalid_id(string json)
    {
        var tool = new PrepareCancellationTool(NewMock());

        var result = await tool.InvokeAsync(Args(json), Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("MISSING_RESERVATION_ID", result.ErrorCode);
    }

    [Fact]
    public async Task Prepare_cancellation_requires_authenticated_user()
    {
        var tool = new PrepareCancellationTool(NewMock());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.InvokeAsync(Args("""{"reservation_id":2}"""), Context(userId: null), CancellationToken.None));
    }

    [Fact]
    public async Task Prepare_cancellation_propagates_backend_error()
    {
        var tool = new PrepareCancellationTool(NewMock());

        var result = await tool.InvokeAsync(Args("""{"reservation_id":999}"""), Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("RESERVATION_NOT_FOUND", result.ErrorCode);
        Assert.Null(result.PendingAction);
    }

    [Theory]
    [InlineData("user001", 2, 100, "75.000đ")]
    [InlineData("user002", 3, 0, "0đ")]
    public async Task Prepare_cancellation_builds_pending_draft_with_refund_quote(string userId, int reservationId, int expectedPercent, string expectedAmount)
    {
        var tool = new PrepareCancellationTool(NewMock());
        var now = VietnamTime.Now;

        var result = await tool.InvokeAsync(Args($$"""{"reservation_id":{{reservationId}}}"""), Context(userId: userId, now: now), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("awaiting_user_confirmation", result.Status);
        var pending = result.PendingAction!;
        Assert.Equal(PendingActionKind.CancelReservation, pending.Kind);
        Assert.Equal(userId, pending.UserId);
        Assert.Equal(reservationId, pending.ReservationId);
        Assert.Equal(now.AddMinutes(15), pending.ExpiresAt);

        var data = result.ToModelPayload()["data"]!;
        Assert.Equal(expectedPercent, data["refund_percent"]!.GetValue<int>());
        Assert.Equal(expectedAmount, data["refund_amount"]!.GetValue<string>());
        Assert.Contains("CHƯA huỷ", data["instruction"]!.GetValue<string>());
    }
}
