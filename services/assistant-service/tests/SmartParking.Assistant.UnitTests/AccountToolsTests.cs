using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

public class AccountToolsTests
{
    private static MockParkingBackendClient NewMock() =>
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static ToolArguments Args(string json) => new((JsonObject)JsonNode.Parse(json)!);

    private static ToolContext Context(string? userId = "user001", DateTimeOffset? now = null) => new()
    {
        ConversationId = "c1",
        UserId = userId,
        Now = now ?? DateTimeOffset.Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };

    // ── GetMyVehiclesTool ──

    [Fact]
    public async Task Get_my_vehicles_returns_registered_vehicles_and_empty_for_new_user()
    {
        var tool = new GetMyVehiclesTool(NewMock());
        Assert.Equal("get_my_vehicles", tool.Name);
        Assert.True(tool.RequiresAuthentication);
        Assert.Null(tool.Parameters);

        var res = (await tool.InvokeAsync(Args("{}"), Context("user001"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(2, res["total"]!.GetValue<int>());
        Assert.Equal(["51K-123.45", "30A-678.90"], res["vehicles"]!.AsArray().Select(v => v!["plate_number"]!.GetValue<string>()));

        var empty = (await tool.InvokeAsync(Args("{}"), Context("user-none"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(0, empty["total"]!.GetValue<int>());
        Assert.Empty(empty["vehicles"]!.AsArray());
    }

    [Fact]
    public async Task Get_my_vehicles_requires_authentication()
    {
        var tool = new GetMyVehiclesTool(NewMock());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.InvokeAsync(Args("{}"), Context(userId: null), CancellationToken.None));
    }

    // ── FindMyCarTool ──

    [Fact]
    public async Task Find_my_car_formats_utc_camera_observation_in_Vietnam_time()
    {
        var observedAt = new DateTimeOffset(2026, 11, 20, 23, 15, 0, TimeSpan.Zero);
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetActiveSessionsAsync), _ => Task.FromResult<IReadOnlyList<ParkingSessionInfo>>(
            [
                new(1, "51K-123.45", 1, "Bãi A", "G", "A01", observedAt.AddHours(-1), 20_000,
                    new SpotObservation("A01", "Ok", observedAt))
            ])));

        var result = await new FindMyCarTool(backend).InvokeAsync(Args("{}"), Context(now: observedAt), CancellationToken.None);

        var session = Assert.Single(result.ToModelPayload()["data"]!["sessions"]!.AsArray());
        Assert.Equal("camera AI lúc 06:15", session!["located_by"]!.GetValue<string>());
    }

    [Fact]
    public async Task Find_my_car_requires_authentication()
    {
        var tool = new FindMyCarTool(NewMock());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.InvokeAsync(Args("{}"), Context(userId: null), CancellationToken.None));
    }

    [Fact]
    public async Task Find_my_car_formats_session_without_camera_and_reports_empty_when_not_parked()
    {
        var tool = new FindMyCarTool(NewMock());

        // user003 session has Camera == null
        var parked = await tool.InvokeAsync(Args("{}"), Context("user003"), CancellationToken.None);
        var session = parked.ToModelPayload()["data"]!["sessions"]![0]!;
        Assert.Equal("T2-201", session["slot_code"]!.GetValue<string>());
        Assert.Null(session["assigned_slot_code"]);
        Assert.Equal("ghi nhận lúc vào bãi", session["located_by"]!.GetValue<string>());
        Assert.Null(session["spot_warning"]);
        Assert.Single(parked.Actions);

        // user001's 30A-678.90 is owned but not currently parked
        var none = await tool.InvokeAsync(Args("""{"plate_number":"30A-678.90"}"""), Context("user001"), CancellationToken.None);
        var data = none.ToModelPayload()["data"]!;
        Assert.Equal(0, data["total"]!.GetValue<int>());
        Assert.Contains("Không có xe nào", data["note"]!.GetValue<string>());
        Assert.Empty(none.Actions);
    }

    [Fact]
    public async Task Find_my_car_deduplicates_navigate_actions_per_lot_and_skips_missing_lot()
    {
        var now = DateTimeOffset.Now;
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetActiveSessionsAsync), _ => Task.FromResult<IReadOnlyList<ParkingSessionInfo>>(
            [
                new(1, "51K-123.45", 1, "Bãi A", "B1", "A01", now.AddMinutes(-30), 20_000),
                new(2, "30A-678.90", 1, "Bãi A", "B1", "A02", now.AddMinutes(-20), 20_000),
                new(3, "30A-678.90", 99999, "Bãi mất", "G", "G01", now.AddMinutes(-10), 10_000)
            ])),
            (nameof(IParkingBackendClient.GetParkingLotAsync), args => (int)args![0]! == 99999
                ? Task.FromResult<ParkingLotInfo?>(null)
                : NewMock().GetParkingLotAsync((int)args[0]!, CancellationToken.None)));

        var result = await new FindMyCarTool(backend).InvokeAsync(Args("{}"), Context("user001", now), CancellationToken.None);

        var action = Assert.Single(result.Actions);
        Assert.Equal(1, action.LotId);
        Assert.Equal(3, result.ToModelPayload()["data"]!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Find_my_car_with_unowned_plate_does_not_echo_the_plate()
    {
        var tool = new FindMyCarTool(NewMock());

        var result = await tool.InvokeAsync(Args("""{"plate_number":"30H-333.33"}"""), Context("user001"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("VEHICLE_NOT_OWNED", result.ErrorCode);
        Assert.DoesNotContain("30H-333.33", result.ErrorMessage);
        Assert.DoesNotContain("333", result.ErrorMessage);
    }

    [Theory]
    [InlineData("Unexpected", "A09", "A01", "dời xe")]
    [InlineData("WrongVehicle", "A09", "A01", "khách khác đặt trước")]
    [InlineData("WrongType", "M01", "A01", "không dành cho loại xe của bạn")]
    [InlineData("Unverified", "A01", "A01", null)]
    [InlineData("Ok", "A01", "A01", null)]
    public void Spot_warning_handles_every_camera_status(string status, string cameraSlot, string assignedSlot, string? expectedPart)
    {
        var session = new ParkingSessionInfo(1, "51K-123.45", 1, "Bãi A", "G", assignedSlot, DateTimeOffset.Now, 0,
            new SpotObservation(cameraSlot, status, DateTimeOffset.Now));

        var warning = FindMyCarTool.SpotWarning(session);

        if (expectedPart is null) Assert.Null(warning);
        else Assert.Contains(expectedPart, warning);
    }

    // ── GetMyAccountTool ──

    [Fact]
    public async Task Get_my_account_filters_by_section_and_caps_receipts_at_five()
    {
        var now = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.FromHours(7));
        var summary = new AccountSummary(
            [
                new SubscriptionInfo("Bãi 1", "random", "51K-123.45", now.AddDays(-10), now.AddDays(5), null),
                new SubscriptionInfo("Bãi 2", "reserved_24_7", "30A-678.90", now.AddDays(-40), now.AddDays(-3), "A01")
            ],
            [new OutstandingPaymentInfo(30_000, "Phí trễ", now.AddDays(-1))],
            BookingLocked: true,
            Enumerable.Range(1, 7).Select(i => new ReceiptInfo($"Bãi {i}", i * 10_000, "MoMo", now.AddDays(-i), $"Lượt {i}")).ToList());
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetAccountAsync), _ => Task.FromResult(summary)));
        var tool = new GetMyAccountTool(backend, Options.Create(new AssistantOptions { ExtendedTools = true }));

        var subs = (await tool.InvokeAsync(Args("""{"section":"subscriptions"}"""), Context("user001", now), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.NotNull(subs["subscriptions"]);
        Assert.Null(subs["outstanding_payments"]);
        Assert.Null(subs["recent_receipts"]);
        Assert.Null(subs["note"]);
        Assert.Equal("chỗ ngẫu nhiên", subs["subscriptions"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("chỗ cố định 24/7", subs["subscriptions"]![1]!["type"]!.GetValue<string>());
        Assert.Equal(0, subs["subscriptions"]![1]!["days_left"]!.GetValue<int>());

        var payments = (await tool.InvokeAsync(Args("""{"section":"payments"}"""), Context("user001", now), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Null(payments["subscriptions"]);
        Assert.NotNull(payments["outstanding_payments"]);
        Assert.True(payments["booking_locked"]!.GetValue<bool>());
        Assert.Contains("khoá đặt chỗ", payments["note"]!.GetValue<string>());

        var receipts = (await tool.InvokeAsync(Args("""{"section":"receipts"}"""), Context("user001", now), CancellationToken.None)).ToModelPayload()["data"]!;
        var list = receipts["recent_receipts"]!.AsArray();
        Assert.Equal(5, list.Count);
        Assert.Equal("Lượt 1", list[0]!["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task Get_my_account_requires_authentication()
    {
        var tool = new GetMyAccountTool(NewMock(), Options.Create(new AssistantOptions { ExtendedTools = true }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.InvokeAsync(Args("{}"), Context(userId: null), CancellationToken.None));
    }

    // ── GetMyReservationsTool ──

    [Fact]
    public async Task Get_my_reservations_filters_upcoming_by_default_and_returns_all_when_requested()
    {
        var tool = new GetMyReservationsTool(NewMock());
        Assert.Equal("get_my_reservations", tool.Name);
        Assert.True(tool.RequiresAuthentication);

        var upcoming = (await tool.InvokeAsync(Args("{}"), Context("user001"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal("upcoming", upcoming["scope"]!.GetValue<string>());
        Assert.Equal(1, upcoming["total"]!.GetValue<int>());
        Assert.Equal(ReservationStatus.Confirmed, upcoming["reservations"]![0]!["status"]!.GetValue<string>());

        var all = (await tool.InvokeAsync(Args("""{"scope":"all"}"""), Context("user001"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal("all", all["scope"]!.GetValue<string>());
        Assert.Equal(2, all["total"]!.GetValue<int>());

        // user002 has PendingPayment with HoldExpiresAt → pay_before present
        var pending = (await tool.InvokeAsync(Args("{}"), Context("user002"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.NotNull(pending["reservations"]![0]!["pay_before"]);

        var empty = (await tool.InvokeAsync(Args("""{"scope":"all"}"""), Context("user003"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal(0, empty["total"]!.GetValue<int>());
        Assert.Empty(empty["reservations"]!.AsArray());
    }

    [Fact]
    public async Task Get_my_reservations_requires_authentication()
    {
        var tool = new GetMyReservationsTool(NewMock());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tool.InvokeAsync(Args("{}"), Context(userId: null), CancellationToken.None));
    }

    [Theory]
    [InlineData("{}", "liệt kê vài đặt chỗ gần đây của tôi")]
    [InlineData("{\"scope\":\"all\"}", "xem các đặt chỗ của tôi")]
    public async Task Reservation_history_does_not_depend_on_an_active_booking(string arguments, string message)
    {
        var activeCalls = 0;
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetUserReservationsAsync), _ =>
            {
                activeCalls++;
                return Task.FromResult<IReadOnlyList<ReservationInfo>>([]);
            }));
        var tool = new GetMyReservationsTool(backend);
        var context = new ToolContext
        {
            ConversationId = "c1", UserId = "user001", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15),
            UserMessage = message
        };

        var history = (await tool.InvokeAsync(Args(arguments), context, CancellationToken.None)).ToModelPayload()["data"]!;

        Assert.Equal("all", history["scope"]!.GetValue<string>());
        Assert.NotEmpty(history["reservations"]!.AsArray());
        Assert.Equal(0, activeCalls);

        var upcoming = (await tool.InvokeAsync(Args("{}"), Context("user001"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Empty(upcoming["reservations"]!.AsArray());
        Assert.Equal(1, activeCalls);
    }

    [Fact]
    public async Task Get_my_reservations_reads_a_typed_code_and_past_wording()
    {
        var tool = new GetMyReservationsTool(NewMock());
        static ToolContext Asking(string message) => new()
        {
            ConversationId = "c1", UserId = "user001", UserMessage = message, Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15)
        };

        var unknown = await tool.InvokeAsync(Args("{}"), Asking("cho mình xem đặt chỗ RES-20261299-000000"), CancellationToken.None);
        Assert.False(unknown.Success);
        Assert.Equal("RESERVATION_NOT_FOUND", unknown.ErrorCode);
        Assert.Contains("không tìm thấy", unknown.ErrorMessage);

        var recent = (await tool.InvokeAsync(Args("{}"), Asking("liệt kê vài đặt chỗ gần đây của tôi"), CancellationToken.None)).ToModelPayload()["data"]!;
        Assert.Equal("all", recent["scope"]!.GetValue<string>());
        Assert.Equal(2, recent["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_typed_reservation_code_can_find_an_older_cancelled_booking_without_an_active_one()
    {
        const string code = "RES-20261130-793294";
        var historic = new ReservationInfo(41, "51G-123.45", 501, "Bãi A", "A1", DateTimeOffset.Now.AddDays(-10),
            DateTimeOffset.Now.AddDays(-10).AddHours(2), null, ReservationStatus.Cancelled, false, 40_000) { Code = code };
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetUserReservationsAsync), _ => Task.FromResult<IReadOnlyList<ReservationInfo>>([])),
            (nameof(IParkingBackendClient.FindReservationByCodeAsync), args => Task.FromResult<ReservationInfo?>((string)args![0]! == "user001"
                && string.Equals((string)args[1]!, code, StringComparison.OrdinalIgnoreCase) ? historic : null)));
        var tool = new GetMyReservationsTool(backend);
        var context = new ToolContext
        {
            ConversationId = "c1", UserId = "user001", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(15),
            UserMessage = $"xem đặt chỗ {code.ToLowerInvariant()}"
        };

        var result = await tool.InvokeAsync(Args("{}"), context, CancellationToken.None);

        Assert.True(result.Success);
        var row = Assert.Single(result.ToModelPayload()["data"]!["reservations"]!.AsArray())!;
        Assert.Equal(code, row["code"]!.GetValue<string>());
        Assert.Equal(ReservationStatus.Cancelled, row["status"]!.GetValue<string>());
    }
}
