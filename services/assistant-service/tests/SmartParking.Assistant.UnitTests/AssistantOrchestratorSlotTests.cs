using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.DTOs;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Domain.ValueObjects;

namespace SmartParking.Assistant.UnitTests;

// Slot design 03/12, step 2 (shadow): the orchestrator keeps TaskSlots per turn and commits them with the history (review S2)
public partial class AssistantOrchestratorTests
{
    [Fact]
    public async Task Slots_are_committed_with_the_history_of_a_booking_turn()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, store, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));

        var turn = await Chat(orch)(BookingMultiTurnTests.Turn1);
        var slots = store.Find(turn.ConversationId, "user001")!.Slots;

        var draft = turn.PendingActions.Single();
        Assert.Equal(1, slots.Turn);
        Assert.Equal(TaskFlow.Reservation, slots.Flow);
        Assert.Equal(501, slots.LotId?.Value);
        Assert.Equal(SlotSource.User, slots.LotId?.Source);
        Assert.Equal("51G-123.45", slots.Plate?.Value);
        Assert.Equal(draft.Reservation!.StartTime, slots.StartAt);
        Assert.Equal(draft.Reservation.DurationMinutes, slots.StayMinutes);
        Assert.Equal(draft.Id, slots.DraftId);
    }

    [Fact]
    public async Task A_turn_the_llm_failed_leaves_the_committed_slots_untouched()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, store, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."),
            QueueLlm.Fails(LlmErrorKind.Starting));
        var say = Chat(orch);

        var first = await say(BookingMultiTurnTests.Turn1);
        var conversation = store.Find(first.ConversationId, "user001")!;
        var committed = conversation.Slots;
        var failed = await say("đổi sang 8h tối nhé");

        Assert.True(failed.Degraded);
        Assert.Same(committed, conversation.Slots);
        Assert.Equal(1, conversation.Slots.Turn);
        Assert.Equal(new TimeOnly(17, 0), conversation.Slots.Start?.Value);
    }

    [Fact]
    public async Task Cancelling_the_main_draft_clears_the_slots_but_another_id_does_not()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, store, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));

        var turn = await Chat(orch)(BookingMultiTurnTests.Turn1);
        var conversation = store.Find(turn.ConversationId, "user001")!;
        await orch.ResolvePendingActionAsync(turn.ConversationId, "not-the-draft", true, CancellationToken.None);
        Assert.Equal(TaskFlow.Reservation, conversation.Slots.Flow);

        var resolved = await orch.ResolvePendingActionAsync(turn.ConversationId, turn.PendingActions.Single().Id, false, CancellationToken.None);

        Assert.Equal(ActionResolutionStatus.Rejected, resolved.Status);
        Assert.Equal(TaskFlow.None, conversation.Slots.Flow);
        Assert.Null(conversation.Slots.LotId);
        Assert.Equal(1, conversation.Slots.Turn);
    }

    [Fact]
    public async Task A_policy_refusal_keeps_the_slots_blocked_on_the_same_draft()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var backend = StubBackend.Over(DraftingBackend(BookingMultiTurnTests.Camry),
            (nameof(IParkingBackendClient.CreateReservationAsync), _ => Task.FromResult(BackendResult<ReservationInfo>.Fail(
                PendingActionExecutor.PolicyNotAccepted, "Vui lòng đồng ý chính sách."))),
            (nameof(IParkingBackendClient.GetParkingLotAsync), _ => Task.FromResult<ParkingLotInfo?>(BookingMultiTurnTests.LotA)));
        var (orch, llm, store, _) = BuildOrchestrator(backend);
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));

        var turn = await Chat(orch)(BookingMultiTurnTests.Turn1);
        var draft = turn.PendingActions.Single();
        await orch.ResolvePendingActionAsync(turn.ConversationId, draft.Id, true, CancellationToken.None);
        var slots = store.Find(turn.ConversationId, "user001")!.Slots;

        Assert.Equal(PendingActionExecutor.PolicyNotAccepted, slots.BlockedBy);
        Assert.Equal(draft.Id, slots.DraftId);
        Assert.Equal(501, slots.LotId?.Value);
    }

    [Fact]
    public async Task Guests_get_no_slots()
    {
        var (orch, llm, store, _) = BuildOrchestrator(userId: null);
        llm.Enqueue(QueueLlm.Text("Chào bạn, bãi A ở quận 1."));

        var turn = await orch.ChatAsync(new ChatTurnInput("bãi xe nhiều tầng A ở đâu", null, AssistantChannel.Text, null), CancellationToken.None);

        var slots = store.Find(turn.ConversationId, null)!.Slots;
        Assert.Equal(0, slots.Turn);
        Assert.Null(slots.LotId);
    }

    [Fact]
    public async Task The_vehicle_list_loaded_for_the_slots_is_reused_by_the_repair()   // design N7
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var loads = 0;
        var backend = StubBackend.Over(DraftingBackend(BookingMultiTurnTests.Camry),
            (nameof(IParkingBackendClient.GetUserVehiclesAsync), _ => { loads++; return Task.FromResult<IReadOnlyList<VehicleInfo>>([BookingMultiTurnTests.Camry]); }));
        var (orch, llm, _, _) = BuildOrchestrator(backend);
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));

        var turn = await Chat(orch)(BookingMultiTurnTests.Turn1);

        Assert.Single(turn.PendingActions);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task A_verified_plate_in_the_slots_stays_known_after_its_turn_left_the_history()   // design S1b
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry),
            options: new AssistantOptions { SupportContact = "1900 1234", MaxHistoryMessages = 1 });
        const string answer = "Xe của bạn là 51G-123.45.";
        llm.Enqueue(QueueLlm.Text("Dạ mình ghi nhận rồi."), QueueLlm.Text("Không có gì."), QueueLlm.Text(answer));
        var say = Chat(orch);

        await say("xe 51G-123.45 nhé");
        await say("cảm ơn");
        var reply = await say("xe mình là xe nào");

        Assert.Equal(answer, reply.Reply);
    }

    [Fact]
    public async Task A_monthly_pass_is_remembered_over_three_turns_and_the_user_correction_wins()   // design step 5
    {
        var backend = NewMock();
        var lot = (await backend.GetParkingLotsAsync(CancellationToken.None)).First(l => l.MonthlyPlans.Any(p => p.Type == "random"));
        var plate = (await backend.GetUserVehiclesAsync("user001", CancellationToken.None)).First().PlateNumber;
        var (orch, llm, store, _) = BuildOrchestrator(backend);
        // The model only asks back, then calls with a stale month count and no lot, plan or plate
        llm.Enqueue(QueueLlm.Text("Bạn muốn gói cố định hay ngẫu nhiên?"), QueueLlm.Text("Mình ghi nhận gói ngẫu nhiên."),
            QueueLlm.Calls(("prepare_monthly_pass", """{"months":3}""")), QueueLlm.Text("Bản nháp vé tháng đây."));
        var say = Chat(orch);

        await say($"đăng ký vé tháng {lot.Name} 3 tháng cho xe {plate}");
        await say("gói ngẫu nhiên");
        var last = await say("à 6 tháng nhé, đăng ký luôn");

        var pass = Assert.Single(last.PendingActions).MonthlyPass;
        Assert.NotNull(pass);
        Assert.Equal(lot.Id, pass.LotId);
        Assert.Equal(6, pass.Months);
        Assert.Equal("Random", pass.PlanType);
        Assert.True(PlateNumber.AreEqual(plate, pass.PlateNumber));
        Assert.Equal(TaskFlow.MonthlyPass, store.Find(last.ConversationId, "user001")!.Slots.Flow);
    }

    [Fact]
    public async Task A_time_change_after_the_booking_turn_left_the_history_still_drafts()   // design step 3, S1c
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry),
            options: new AssistantOptions { SupportContact = "1900 1234", MaxHistoryMessages = 2 });
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."),
            QueueLlm.Text("Không có gì."), QueueLlm.Text("Dạ."),
            QueueLlm.Calls(("prepare_reservation", "{}")), QueueLlm.Text("Bản nháp mới."));
        var say = Chat(orch);

        await say(BookingMultiTurnTests.Turn1);
        await say("cảm ơn");
        await say("ok bạn");
        var changed = await say("đổi sang 8h tối nhé");

        Assert.True(changed.PendingActions.Any(p => p.Reservation is not null), changed.Reply + " | " + string.Join(" ; ", llm.Requests.Last().Messages.Select(m => m.Text + m.ToolResult?.ToJsonString() + string.Join(",", m.ToolCalls.Select(c => c.Arguments.ToJsonString())))));
        var draft = Assert.Single(changed.PendingActions, p => p.Reservation is not null).Reservation!;
        Assert.Equal(501, draft.LotId);
        Assert.Equal("51G-123.45", draft.PlateNumber);
        Assert.Equal(20, draft.StartTime.ToVietnam().Hour);
        Assert.True(draft.DurationMinutes is > 0 and <= 180);
    }

    [Fact]
    public async Task Multi_turn_from_now_until_morning_keeps_now_start_and_morning_end_after_location_retry()
    {
        var lateNight = new DateTimeOffset(2026, 12, 4, 2, 3, 0, TimeSpan.FromHours(7));
        using var _ = VietnamTime.TravelTo(lateNight);
        var gps = new GeoPoint(10.80, 106.72);
        var backend = DraftingBackend(BookingMultiTurnTests.Vf8, BookingMultiTurnTests.Camry);
        var (orch, llm, _, _) = BuildOrchestrator(backend);
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", "{}")),
            QueueLlm.Calls(("search_nearby_parking_lots", "{}")),
            QueueLlm.Text("Mình chưa biết gần nhất ở đâu."),
            QueueLlm.Calls(("prepare_reservation", "{}")),
            QueueLlm.Calls(("search_nearby_parking_lots", "{}")),
            QueueLlm.Text("Mình đã soạn bản nháp tới 09:00."));

        Task<AssistantTurnResult> Say(string msg, GeoPoint? loc = null) => orch.ChatAsync(
            new ChatTurnInput(ConversationId: "conv-fromnow-retry", Message: msg, Channel: AssistantChannel.Text, Location: loc),
            CancellationToken.None);

        var t1 = await Say("Đặt chỗ trước giúp mình");
        Assert.Contains("xe nào", t1.Reply);

        var convId = t1.ConversationId;
        Task<AssistantTurnResult> Continue(string msg, GeoPoint? loc = null) => orch.ChatAsync(
            new ChatTurnInput(ConversationId: convId, Message: msg, Channel: AssistantChannel.Text, Location: loc),
            CancellationToken.None);

        await Continue("xe điện, bãi gần nhấc, bây giờ đến 9h sang");
        await Continue("đã bật định vị, tiếp tục đặt chỗ", gps);
        var final = await Continue("bãi gần đây nhất", gps);

        var draft = Assert.Single(final.PendingActions, p => p.Reservation is not null).Reservation!;
        Assert.Equal("51K-999.88", draft.PlateNumber);
        Assert.Equal("2026-12-04T02:05", $"{draft.StartTime.ToVietnam():yyyy-MM-dd'T'HH:mm}");
        Assert.Equal("2026-12-04T09:00", $"{draft.StartTime.AddMinutes(draft.DurationMinutes).ToVietnam():yyyy-MM-dd'T'HH:mm}");
    }
}
