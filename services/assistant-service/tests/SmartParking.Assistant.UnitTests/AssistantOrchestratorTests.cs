using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Abstractions.Directions;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.DTOs;
using SmartParking.Assistant.Application.Knowledge;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Application.Tools.Directions;
using SmartParking.Assistant.Application.Tools.ParkingLots;
using SmartParking.Assistant.Application.Tools.Reservations;
using SmartParking.Assistant.Application.Tools.Support;
using SmartParking.Assistant.Domain.Enums;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;
using SmartParking.Assistant.Infrastructure.Directions;
using SmartParking.Assistant.Infrastructure.Persistence;

namespace SmartParking.Assistant.UnitTests;

public partial class AssistantOrchestratorTests
{
    private static MockParkingBackendClient NewMock() =>
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private sealed class FakeUser(string? userId) : ICurrentUser
    {
        public string? UserId { get; set; } = userId;
        public bool IsAuthenticated => UserId is not null;
    }

    private sealed class QueueLlm(string name = "Local") : ILlmClient
    {
        private readonly Queue<Func<LlmRequest, LlmResponse>> _steps = new();
        public List<LlmRequest> Requests { get; } = [];
        public string Name => name;
        public bool IsConfigured => true;

        public void Enqueue(params Func<LlmRequest, LlmResponse>[] steps)
        {
            foreach (var step in steps) _steps.Enqueue(step);
        }

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_steps.Dequeue()(request));
        }

        public static Func<LlmRequest, LlmResponse> Text(string text, string finish = "stop") => _ => new LlmResponse
        {
            Message = LlmMessage.Assistant(text),
            Model = "local:test",
            FinishReason = finish
        };

        public static Func<LlmRequest, LlmResponse> Calls(params (string Name, string Json)[] calls) => _ => new LlmResponse
        {
            Message = new LlmMessage
            {
                Role = LlmRole.Assistant,
                ToolCalls = calls.Select((c, i) => new LlmToolCall($"c_{i}", c.Name, (JsonObject)JsonNode.Parse(c.Json)!)).ToList()
            },
            Model = "local:test",
            FinishReason = "tool_calls"
        };

        public static Func<LlmRequest, LlmResponse> Blocked() => _ => new LlmResponse
        {
            Message = LlmMessage.Assistant(""),
            Model = "local:test",
            FinishReason = "content_filter",
            IsBlocked = true
        };

        public static Func<LlmRequest, LlmResponse> Fails(LlmErrorKind kind) =>
            _ => throw new LlmException(kind, $"llm error: {kind}");
    }

    private static (AssistantOrchestrator Orchestrator, QueueLlm Llm, MemoryConversationStore Store, FakeUser User) BuildOrchestrator(
        IParkingBackendClient? backend = null,
        string? userId = "user001",
        AssistantOptions? options = null,
        QueueLlm? llm = null,
        IDirectionsService? directions = null)
    {
        backend ??= NewMock();
        llm ??= new QueueLlm();
        var user = new FakeUser(userId);
        var opts = Options.Create(options ?? new AssistantOptions { SupportContact = "1900 1234" });
        var llmOpts = Options.Create(new LlmOptions { Providers = ["Local"] });
        var mapsOpts = Options.Create(new GoogleMapsOptions());
        directions ??= new EstimatedDirectionsClient();

        AssistantTool[] tools =
        [
            new SearchNearbyParkingLotsTool(backend, opts),
            new GetParkingLotsTool(backend, opts),
            new EstimateParkingFeeTool(backend),
            new GetDirectionsTool(backend, directions, mapsOpts, NullLogger<GetDirectionsTool>.Instance),
            new StartNavigationTool(backend, mapsOpts),
            new GetParkingPoliciesTool(backend, new PolicyRetriever()),
            new GetMyVehiclesTool(backend),
            new FindMyCarTool(backend),
            new GetMyReservationsTool(backend),
            new GetMyAccountTool(backend, opts),
            new PrepareReservationTool(backend),
            new PrepareCancellationTool(backend),
            new GetMonthlyPassQuoteTool(backend),
            new PrepareMonthlyPassTool(backend),
            new EscalateToHumanTool(opts)
        ];

        var registry = new ToolRegistry(tools, NullLogger<ToolRegistry>.Instance);
        var router = new LlmRouter([llm], llmOpts, NullLogger<LlmRouter>.Instance);
        var repair = new ToolCallRepair(backend);
        var store = new MemoryConversationStore(new MemoryCache(new MemoryCacheOptions()), opts);
        var executor = new PendingActionExecutor(backend, NullLogger<PendingActionExecutor>.Instance);
        var fallback = new FallbackResponder(backend, opts, NullLogger<FallbackResponder>.Instance);
        var orchestrator = new AssistantOrchestrator(
            router, registry, repair, store, executor, fallback, user, backend, opts, NullLogger<AssistantOrchestrator>.Instance);
        return (orchestrator, llm, store, user);
    }

    [Fact]
    public async Task Payment_card_message_is_stopped_immediately_and_not_saved()
    {
        var (orch, llm, store, _) = BuildOrchestrator();

        var result = await orch.ChatAsync(new ChatTurnInput("thẻ 4111 1111 1111 1111", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Equal(PaymentCardGuard.Reply, result.Reply);
        Assert.True(result.ReplyIsSynthetic);
        Assert.Empty(llm.Requests);
        Assert.Empty(store.Find(result.ConversationId, "user001")!.Messages);
    }

    [Fact]
    public async Task Profile_and_guest_booking_answers_are_synthetic_and_keep_pii_out_of_history()
    {
        var profileBackend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetProfileAsync), _ => Task.FromResult<UserProfile?>(new UserProfile("Nguyễn An", "0909888777", "a***@mail.com"))));
        var (orch, llm, store, user) = BuildOrchestrator(backend: profileBackend, userId: "user001");

        var profileTurn = await orch.ChatAsync(new ChatTurnInput("tên của tôi là gì?", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.Contains("Nguyễn An", profileTurn.Reply);
        Assert.True(profileTurn.ReplyIsSynthetic);
        Assert.Empty(llm.Requests);
        var conv = store.Find(profileTurn.ConversationId, "user001")!;
        Assert.DoesNotContain(conv.Messages, m => (m.Text ?? "").Contains("Nguyễn An"));

        user.UserId = null;
        var guestTurn = await orch.ChatAsync(new ChatTurnInput("đặt chỗ ở bãi Tao Đàn lúc 9 giờ mai", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.Equal(GuestBooking.Reply, guestTurn.Reply);
        Assert.True(guestTurn.ReplyIsSynthetic);
        Assert.Empty(llm.Requests);
    }

    [Fact]
    public async Task Server_answered_floor_price_and_comparison_questions_skip_llm()
    {
        var lotA = new ParkingLotInfo(101, "a", "Bãi xe Alpha", "1 Đường A", 10.77, 106.70, 100, 40, 20_000, 50_000, "24/7", true, false, true, false)
        {
            PriceNote = "20.000đ mỗi giờ",
            Floors = [new FloorAvailability("Tầng 1", 40, 100)]
        };
        var lotB = new ParkingLotInfo(102, "b", "Bãi xe Beta", "2 Đường B", 10.78, 106.71, 80, 20, 15_000, 0, "24/7", true, false, false, false)
        {
            PriceNote = "15.000đ mỗi giờ",
            Floors = [new FloorAvailability("Tầng trệt", 20, 80)]
        };
        var smallBackend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([lotA, lotB])),
            (nameof(IParkingBackendClient.EstimateFeeAsync), _ => Task.FromResult(BackendResult<FeeQuote>.Ok(new FeeQuote(101, "Bãi xe Alpha", 120, 40_000, ["40.000đ"])))));
        var (orch, llm, _, _) = BuildOrchestrator(backend: smallBackend);

        var floorRes = await orch.ChatAsync(new ChatTurnInput("Bãi xe Alpha tầng nào còn nhiều chỗ nhất?", null, AssistantChannel.Text, null), CancellationToken.None);
        var priceRes = await orch.ChatAsync(new ChatTurnInput("giá bãi xe Alpha", null, AssistantChannel.Text, null), CancellationToken.None);
        var cmpRes = await orch.ChatAsync(new ChatTurnInput("so sánh hai bãi nên chọn bãi nào", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Contains("Tầng 1", floorRes.Reply);
        Assert.Contains("20.000đ", priceRes.Reply);
        Assert.Contains("So sánh các bãi", cmpRes.Reply);
        Assert.True(floorRes.ReplyIsSynthetic && priceRes.ReplyIsSynthetic && cmpRes.ReplyIsSynthetic);
        Assert.Empty(llm.Requests);
    }

    [Fact]
    public async Task Server_answer_backend_failure_falls_back_to_llm_without_breaking_turn()
    {
        var failingLots = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromException<IReadOnlyList<ParkingLotInfo>>(new HttpRequestException("down"))));
        var (orch, llm, _, _) = BuildOrchestrator(backend: failingLots);
        llm.Enqueue(QueueLlm.Text("Xin lỗi, bạn hỏi bãi nào cụ thể?"));

        var res = await orch.ChatAsync(new ChatTurnInput("bảng giá bãi Tao Đàn", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.False(res.ReplyIsSynthetic);
        Assert.Single(llm.Requests);
        Assert.Equal("Xin lỗi, bạn hỏi bãi nào cụ thể?", res.Reply);
    }

    [Fact]
    public async Task Blocked_and_empty_and_too_many_rounds_replies_return_safe_synthetic_messages()
    {
        var (orch, llm, _, _) = BuildOrchestrator(options: new AssistantOptions { MaxToolRoundsPerTurn = 2 });

        llm.Enqueue(QueueLlm.Blocked());
        var blocked = await orch.ChatAsync(new ChatTurnInput("nội dung bị chặn", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.True(blocked.ReplyIsSynthetic);
        Assert.Contains("không thể hỗ trợ", blocked.Reply);

        llm.Enqueue(QueueLlm.Text("   "));
        var empty = await orch.ChatAsync(new ChatTurnInput("ừm", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.True(empty.ReplyIsSynthetic);
        Assert.Contains("chưa tạo được câu trả lời", empty.Reply);

        llm.Enqueue(
            QueueLlm.Calls(("get_parking_policies", "{}")),
            QueueLlm.Calls(("get_parking_policies", "{}")));
        var loop = await orch.ChatAsync(new ChatTurnInput("chính sách", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.True(loop.ReplyIsSynthetic);
        Assert.Contains("hơi phức tạp", loop.Reply);
        Assert.Equal(2, loop.ToolCalls.Count);
    }

    [Fact]
    public async Task Repairs_tool_call_in_history_and_rewrites_ungrounded_spots_and_travel_mode()
    {
        var (orch, llm, store, _) = BuildOrchestrator();
        llm.Enqueue(
            QueueLlm.Calls(("search_nearby_parking_lots", "{}")),
            QueueLlm.Calls(("get_directions", """{"lot_id":3}""")),
            QueueLlm.Text("Đi ô tô tới Bãi đỗ Công viên Tao Đàn mất 10 phút, còn 999 chỗ."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("đi xe máy tới bãi ở Quận 1 mất bao lâu?", null, AssistantChannel.Text, new GeoPoint(10.77, 106.70)),
            CancellationToken.None);

        Assert.Equal("get_parking_lots", res.ToolCalls[0].Name);
        Assert.NotNull(res.ToolCalls[0].Repair);
        Assert.Equal("get_directions", res.ToolCalls[1].Name);
        Assert.StartsWith("Đi xe máy tới Bãi đỗ Công viên Tao Đàn", res.Reply);
        Assert.Contains("còn 17 chỗ", res.Reply);
        var history = store.Find(res.ConversationId, "user001")!.Messages;
        Assert.Contains(history, m => m.ToolCalls.Any(c => c.Name == "get_parking_lots"));
        Assert.Equal(res.Reply, history[^1].Text);
    }

    [Fact]
    public async Task Leaking_reply_is_replaced_with_last_error_message_and_excluded_from_history()
    {
        var (orch, llm, store, _) = BuildOrchestrator();
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":99999,"start_time":"2030-01-01T10:00","duration_minutes":60}""")),
            QueueLlm.Text("Hãy gọi get_parking_lots với area_keyword."));

        var res = await orch.ChatAsync(new ChatTurnInput("đặt chỗ", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.True(res.ReplyIsSynthetic);
        Assert.DoesNotContain("area_keyword", res.Reply);
        // The last tool error (the Backend asks which car) replaces the leaking reply
        Assert.Contains("xe nào", res.Reply);
        var history = store.Find(res.ConversationId, "user001")!.Messages;
        Assert.DoesNotContain(history, m => (m.Text ?? "").Contains("area_keyword"));
    }

    [Fact]
    public async Task All_not_available_tool_round_short_circuits_without_second_llm_call()
    {
        var llm = new QueueLlm();
        llm.Enqueue(QueueLlm.Calls(("get_parking_policies", "{}")));

        // Force BackendFeatureUnavailableException via a stubbed backend when corpus is empty:
        // build custom orchestrator with empty PolicyRetriever.
        var backend = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetPoliciesAsync), _ => throw new BackendFeatureUnavailableException("quy định")));
        var opts = Options.Create(new AssistantOptions());
        var registry = new ToolRegistry([new GetParkingPoliciesTool(backend, new PolicyRetriever([]))], NullLogger<ToolRegistry>.Instance);
        var router = new LlmRouter([llm], Options.Create(new LlmOptions { Providers = ["Local"] }), NullLogger<LlmRouter>.Instance);
        var store = new MemoryConversationStore(new MemoryCache(new MemoryCacheOptions()), opts);
        var custom = new AssistantOrchestrator(
            router, registry, new ToolCallRepair(backend), store,
            new PendingActionExecutor(backend, NullLogger<PendingActionExecutor>.Instance),
            new FallbackResponder(backend, opts, NullLogger<FallbackResponder>.Instance),
            new FakeUser("user001"), backend, opts, NullLogger<AssistantOrchestrator>.Instance);

        var res = await custom.ChatAsync(new ChatTurnInput("quy định hoàn tiền?", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.True(res.ReplyIsSynthetic);
        Assert.Contains("quy định", res.Reply);
        Assert.Single(llm.Requests);
    }

    [Fact]
    public async Task Missing_directions_guard_invokes_get_directions_and_keeps_navigate_buttons_filtered()
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        llm.Enqueue(
            QueueLlm.Calls(("get_parking_lots", """{"area_keyword":"Quận 1"}""")),
            QueueLlm.Text("Từ đây tới Bãi đỗ Công viên Tao Đàn mất khoảng 5 phút."),
            QueueLlm.Text("Đi tới Bãi đỗ Công viên Tao Đàn mất 7 phút."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("đi tới Bãi đỗ Công viên Tao Đàn bao xa?", null, AssistantChannel.Text, new GeoPoint(10.77, 106.70)),
            CancellationToken.None);

        Assert.Equal(["get_parking_lots", "get_directions"], res.ToolCalls.Select(c => c.Name));
        Assert.NotNull(res.ToolCalls[1].Repair);
        Assert.Contains("7 phút", res.Reply);
        Assert.Contains(res.Actions, a => a.Type == "navigate" && a.LotId == 3);
        Assert.DoesNotContain(res.Actions, a => a.Type == "navigate" && a.LotId != 3);
    }

    [Fact]
    public async Task Llm_failure_triggers_fallback_with_deduplicated_actions_and_does_not_write_history()
    {
        var (orch, llm, store, _) = BuildOrchestrator();
        llm.Enqueue(QueueLlm.Fails(LlmErrorKind.Starting));

        var res = await orch.ChatAsync(
            new ChatTurnInput("tìm bãi đỗ gần đây", null, AssistantChannel.Text, new GeoPoint(10.8583, 106.7985)),
            CancellationToken.None);

        Assert.True(res.Degraded);
        Assert.Equal("Starting", res.DegradedReason);
        Assert.Contains("đang khởi động", res.Reply);
        Assert.Contains(res.Actions, a => a.Type == "navigate");
        Assert.Contains(res.Actions, a => a.Type == "contact_support");
        Assert.Empty(store.Find(res.ConversationId, "user001")!.Messages);
    }

    [Fact]
    public async Task Resolve_pending_action_covers_auth_not_found_expired_reject_confirm_and_end_conversation()
    {
        var (orch, llm, store, user) = BuildOrchestrator();
        var tomorrow = VietnamTime.Now.Date.AddDays(1).AddHours(14);
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", $$"""{"lot_id":1,"plate_number":"51K-123.45","start_time":"{{tomorrow:yyyy-MM-dd'T'HH:mm}}","duration_minutes":60}""")),
            QueueLlm.Text("Đã soạn bản nháp."));

        var chat = await orch.ChatAsync(new ChatTurnInput("đặt bãi Vincom Đồng Khởi lúc 14h ngày mai trong 1 tiếng cho xe 51K-123.45", null, AssistantChannel.Text, null), CancellationToken.None);
        var actionId = Assert.Single(chat.PendingActions).Id;

        user.UserId = null;
        var unauth = await orch.ResolvePendingActionAsync(chat.ConversationId, actionId, true, CancellationToken.None);
        Assert.Equal(ActionResolutionStatus.Unauthorized, unauth.Status);

        user.UserId = "user001";
        Assert.Equal(ActionResolutionStatus.NotFound, (await orch.ResolvePendingActionAsync("missing-conv", actionId, true, CancellationToken.None)).Status);
        Assert.Equal(ActionResolutionStatus.NotFound, (await orch.ResolvePendingActionAsync(chat.ConversationId, "missing-act", true, CancellationToken.None)).Status);

        // Confirm succeeds and writes outcome to history
        var ok = await orch.ResolvePendingActionAsync(chat.ConversationId, actionId, true, CancellationToken.None);
        Assert.Equal(ActionResolutionStatus.Completed, ok.Status);
        Assert.Contains("Đã tạo đặt chỗ #", ok.Message);
        Assert.Contains(ok.Actions!, a => a.Type == "open_payment");
        var conv = store.Find(chat.ConversationId, "user001")!;
        Assert.Contains(conv.Messages, m => m.Text?.StartsWith("[Người dùng đã bấm XÁC NHẬN") == true);

        // Expired pending action
        conv.AddPendingAction(new PendingAction("exp1", PendingActionKind.CancelReservation, "user001", "huỷ", VietnamTime.Now.AddMinutes(-1), ReservationId: 2), VietnamTime.Now.AddMinutes(-5));
        var expired = await orch.ResolvePendingActionAsync(chat.ConversationId, "exp1", true, CancellationToken.None);
        Assert.Equal(ActionResolutionStatus.Expired, expired.Status);

        // Reject pending action
        conv.AddPendingAction(new PendingAction("rej1", PendingActionKind.CancelReservation, "user001", "huỷ #2", VietnamTime.Now.AddMinutes(10), ReservationId: 2), VietnamTime.Now);
        var rejected = await orch.ResolvePendingActionAsync(chat.ConversationId, "rej1", false, CancellationToken.None);
        Assert.Equal(ActionResolutionStatus.Rejected, rejected.Status);
        Assert.Contains(conv.Messages, m => m.Text?.StartsWith("[Người dùng đã bấm HUỶ") == true);

        Assert.True(orch.EndConversation(chat.ConversationId));
        Assert.False(orch.EndConversation(chat.ConversationId));
    }

    [Fact]
    public async Task Pending_action_executor_handles_failures_paid_refund_and_unsupported_kind()
    {
        var executor = new PendingActionExecutor(NewMock(), NullLogger<PendingActionExecutor>.Instance);
        var now = VietnamTime.Now;

        var failedCreate = await executor.ExecuteAsync(
            new PendingAction("a1", PendingActionKind.CreateReservation, "user001", "s", now.AddMinutes(5),
                new ReservationRequest(4, "51K-123.45", now.AddHours(2), 60)),
            CancellationToken.None);
        Assert.False(failedCreate.Success);
        Assert.Equal("LOT_FULL", failedCreate.ErrorCode);

        var failedCancel = await executor.ExecuteAsync(
            new PendingAction("a2", PendingActionKind.CancelReservation, "user001", "s", now.AddMinutes(5), ReservationId: 999),
            CancellationToken.None);
        Assert.False(failedCancel.Success);
        Assert.Equal("RESERVATION_NOT_FOUND", failedCancel.ErrorCode);

        var paidCancel = await executor.ExecuteAsync(
            new PendingAction("a3", PendingActionKind.CancelReservation, "user001", "s", now.AddMinutes(5), ReservationId: 2),
            CancellationToken.None);
        Assert.True(paidCancel.Success);
        Assert.Contains("Số tiền hoàn 75.000đ (100%)", paidCancel.Message);

        var unsupported = await executor.ExecuteAsync(
            new PendingAction("a4", (PendingActionKind)999, "user001", "s", now.AddMinutes(5)),
            CancellationToken.None);
        Assert.False(unsupported.Success);
        Assert.Equal("UNSUPPORTED_ACTION", unsupported.ErrorCode);
    }

    [Fact]
    public async Task Fallback_responder_covers_voice_no_gps_no_lots_and_backend_error()
    {
        var opts = Options.Create(new AssistantOptions { DefaultSearchRadiusKm = 5, SupportContact = "1900 9999" });
        var nearbyFallback = new FallbackResponder(NewMock(), opts, NullLogger<FallbackResponder>.Instance);

        var (voiceReply, voiceActions) = await nearbyFallback.BuildAsync(new GeoPoint(10.8583, 106.7985), AssistantChannel.Voice, CancellationToken.None);
        Assert.DoesNotContain("\n- ", voiceReply);
        Assert.Contains("cách khoảng", voiceReply);
        Assert.Contains(voiceActions, a => a.Type == "contact_support" && a.Detail == "1900 9999");

        var (noGpsReply, noGpsActions) = await nearbyFallback.BuildAsync(null, AssistantChannel.Text, CancellationToken.None);
        Assert.Contains("tạm thời gián đoạn", noGpsReply);
        Assert.Contains("1900 9999", noGpsReply);
        Assert.Single(noGpsActions);

        var (farReply, _) = await nearbyFallback.BuildAsync(new GeoPoint(0, 0), AssistantChannel.Text, CancellationToken.None);
        Assert.Contains("không có bãi còn chỗ trong bán kính 5 km", farReply);

        var broken = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.SearchNearbyLotsAsync), _ => Task.FromException<IReadOnlyList<NearbyLot>>(new HttpRequestException("down"))));
        var brokenFallback = new FallbackResponder(broken, opts, NullLogger<FallbackResponder>.Instance);
        var (brokenReply, brokenActions) = await brokenFallback.BuildAsync(new GeoPoint(10.85, 106.80), AssistantChannel.Text, CancellationToken.None);
        Assert.Contains("1900 9999", brokenReply);
        Assert.Single(brokenActions);
    }

    [Fact]
    public void Conversation_trims_on_user_text_boundary_and_caps_pending_actions()
    {
        var conv = new Conversation("c1", "u1");
        var call = new LlmToolCall("id1", "get_parking_lots", new JsonObject());
        var messages = new List<LlmMessage>
        {
            LlmMessage.User("u1"),
            new() { Role = LlmRole.Assistant, ToolCalls = [call] },
            LlmMessage.ToolResultFor(call, new JsonObject()),
            LlmMessage.Assistant("a1"),
            LlmMessage.User("u2"),
            LlmMessage.Assistant("a2")
        };

        // maxMessages=5 would land on ToolCalls; ReplaceHistory advances to "u2"
        conv.ReplaceHistory(messages, 5);
        Assert.Equal(2, conv.Messages.Count);
        Assert.Equal("u2", conv.Messages[0].Text);

        var now = VietnamTime.Now;
        conv.AddPendingAction(new PendingAction("expired", PendingActionKind.CancelReservation, "u1", "old", now.AddMinutes(-1)), now);
        for (var i = 1; i <= 6; i++)
            conv.AddPendingAction(new PendingAction($"p{i}", PendingActionKind.CancelReservation, "u1", $"s{i}", now.AddMinutes(i)), now);

        Assert.False(conv.PendingActions.ContainsKey("expired"));
        Assert.Equal(5, conv.PendingActions.Count);
        Assert.False(conv.PendingActions.ContainsKey("p1"));
        Assert.True(conv.PendingActions.ContainsKey("p6"));
    }

    [Fact]
    public async Task Load_profile_propagates_session_expired_and_cancellation()
    {
        var expired = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetProfileAsync), _ => Task.FromException<UserProfile?>(new BackendSessionExpiredException())));
        await Assert.ThrowsAsync<BackendSessionExpiredException>(() =>
            AssistantOrchestrator.LoadProfileAsync(expired, "u1", NullLogger.Instance, CancellationToken.None));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelled = StubBackend.Over(NewMock(),
            (nameof(IParkingBackendClient.GetProfileAsync), _ => Task.FromCanceled<UserProfile?>(cts.Token)));
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            AssistantOrchestrator.LoadProfileAsync(cancelled, "u1", NullLogger.Instance, cts.Token));
    }

    [Fact]
    public async Task A_misspelt_lot_is_asked_back_and_a_yes_sends_the_corrected_sentence()   // plan 27/11, GĐ 3; updated 03/12
    {
        var (orch, llm, _, _) = BuildOrchestrator();

        var asked = await orch.ChatAsync(new ChatTurnInput("Bãi Ladmark 81 còn chỗ không", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.StartsWith("Ý bạn là **Bãi đỗ Landmark 81", asked.Reply);
        Assert.Empty(llm.Requests);   // no model call for the question
        Assert.Equal(["Bãi Landmark 81 còn chỗ không", "Không phải"], asked.Actions.Where(a => a.Type == "quick_reply").Select(a => a.Detail));

        llm.Enqueue(QueueLlm.Text("Còn 12 chỗ."));
        await orch.ChatAsync(new ChatTurnInput("đúng", asked.ConversationId, AssistantChannel.Text, null), CancellationToken.None);
        Assert.Equal("Bãi Landmark 81 còn chỗ không", llm.Requests.Single().Messages.Last(m => m.IsUserText).Text);

        llm.Enqueue(QueueLlm.Text("Còn 17 chỗ."));
        await orch.ChatAsync(new ChatTurnInput("bai tao dan", asked.ConversationId, AssistantChannel.Text, null), CancellationToken.None);
        Assert.Contains("Tao Đàn", llm.Requests[^1].Messages.Last(m => m.IsUserText).Text!);

        var again = await orch.ChatAsync(new ChatTurnInput("Bãi Ladmark 81", asked.ConversationId, AssistantChannel.Text, null), CancellationToken.None);
        var no = await orch.ChatAsync(new ChatTurnInput("không phải", again.ConversationId, AssistantChannel.Text, null), CancellationToken.None);
        Assert.Equal(DidYouMean.AskAgainReply, no.Reply);
    }


    [Fact]
    public async Task A_confirmed_address_is_not_asked_again()   // review 28/11: an exact address used to loop
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        var asked = await orch.ChatAsync(new ChatTurnInput("bãi ở 72 Lê Thánh Tôn còn chỗ không", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.StartsWith("Ý bạn là", asked.Reply);

        llm.Enqueue(QueueLlm.Text("Còn 12 chỗ."));
        var chip = asked.Actions.First(a => a.Type == "quick_reply").Detail!;
        var answered = await orch.ChatAsync(new ChatTurnInput(chip, asked.ConversationId, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Equal("Còn 12 chỗ.", answered.Reply);
    }


    [Fact]
    public async Task A_reply_never_claims_a_draft_that_was_not_made()   // live run 28/11
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        // No figure here: a fee the policy documents leave to each lot is replaced by N-18 before this check runs
        const string claim = "Vé tháng tính theo bảng giá của từng bãi. Mình đã soạn bản nháp đăng ký. Bạn bấm Xác nhận trên màn hình để hoàn tất.";
        // The first tool-less answer to a question the policies cover is sent back with the policy tool result (B-PO-05)
        llm.Enqueue(QueueLlm.Text(claim), QueueLlm.Text(claim));

        var turn = await orch.ChatAsync(new ChatTurnInput("vé tháng bao nhiêu", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Empty(turn.PendingActions);
        Assert.Contains("bảng giá của từng bãi", turn.Reply);
        Assert.DoesNotContain("Xác nhận", turn.Reply);
        Assert.EndsWith(ReplyGuard.NoDraftReply, turn.Reply);
    }

    // QA 02/12 (M1–M7): Khôi's five turns must end in a draft for lot A, the car he picked, 17:00–19:00 then 17:00–21:00.
    // Turns 2–3: the model answers with text only (it copied its question) → the server resumes the unfinished draft.
    [Fact]
    public async Task Khois_five_turn_booking_ends_in_the_right_draft()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vios, BookingMultiTurnTests.Vf8));
        const string ask = "Bạn muốn đặt chỗ cho xe nào?";
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text(ask),             // 1: two petrol cars → ask
            QueueLlm.Text(ask), QueueLlm.Text(ask),                                                         // 2: still two petrol cars
            QueueLlm.Text(ask), QueueLlm.Text("Mình đã soạn bản nháp, bạn bấm Xác nhận nhé."),              // 3: the plate picks the Camry
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00–19:00."),
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501,"plate_number":"51G-123.45","start_time":"2026-12-02T17:00","duration_minutes":180}""")),
            QueueLlm.Text("Bản nháp 17:00–21:00."));

        string? id = null;
        async Task<AssistantTurnResult> Say(string message)
        {
            var turn = await orch.ChatAsync(new ChatTurnInput(message, id, AssistantChannel.Text, null), CancellationToken.None);
            id = turn.ConversationId;
            return turn;
        }

        Assert.Empty((await Say(BookingMultiTurnTests.Turn1)).PendingActions);
        Assert.Empty((await Say("xe xăng á")).PendingActions);
        var third = (await Say("51g-12345")).PendingActions.Single().Reservation!;
        var fourth = (await Say("từ 5g đến 7g")).PendingActions.Single().Reservation!;
        var fifth = (await Say("17g đến 21h tối nay")).PendingActions.Single().Reservation!;

        foreach (var (draft, minutes) in new[] { (third, 120), (fourth, 120), (fifth, 240) })
        {
            Assert.Equal(501, draft.LotId);
            Assert.Equal("51G-123.45", draft.PlateNumber);
            Assert.Equal(new DateTimeOffset(2026, 12, 2, 17, 0, 0, TimeSpan.FromHours(7)), draft.StartTime);
            Assert.Equal(minutes, draft.DurationMinutes);
        }
    }

    /// <summary>Lots A/B, the given cars, and a Backend that accepts every draft as asked.</summary>
    private static IParkingBackendClient DraftingBackend(params VehicleInfo[] vehicles) =>
        StubBackend.Over(BookingMultiTurnTests.Backend(vehicles),
            (nameof(IParkingBackendClient.ValidateReservationAsync), args =>
            {
                var r = (ReservationRequest)args![1]!;
                return Task.FromResult(BackendResult<ReservationDraft>.Ok(new ReservationDraft(BookingMultiTurnTests.LotA, r.PlateNumber,
                    r.StartTime, r.StartTime.AddMinutes(r.DurationMinutes), new FeeQuote(r.LotId, "A", r.DurationMinutes, 40000m, []))));
            }));

    private static Func<string, Task<AssistantTurnResult>> Chat(AssistantOrchestrator orch)
    {
        string? id = null;
        return async message =>
        {
            var turn = await orch.ChatAsync(new ChatTurnInput(message, id, AssistantChannel.Text, null), CancellationToken.None);
            id = turn.ConversationId;
            return turn;
        };
    }

    // Review C1/C7: after a failed draft, a question or a dropped booking keeps the model's answer and makes no draft
    [Fact]
    public async Task A_question_or_a_dropped_booking_is_not_turned_back_into_the_old_draft()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vios));
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")),   // the server asks which car: no second model round (N-33)
            QueueLlm.Text("Ô sạc xe điện ở tầng hầm B1."),
            QueueLlm.Text("Dạ vâng."),
            QueueLlm.Text("Gửi 2 tiếng ở bãi B hết 40.000đ."));
        var say = Chat(orch);

        Assert.Empty((await say(BookingMultiTurnTests.Turn1)).PendingActions);
        var question = await say("xe điện sạc ở đâu");
        await say("thôi khỏi");
        var price = await say("gửi 2 tiếng ở bãi B hết bao nhiêu");   // may be priced by the server itself
        var hours = await say("bãi B mở cửa lúc 6h không");

        Assert.Empty(question.PendingActions);
        Assert.Equal("Ô sạc xe điện ở tầng hầm B1.", question.Reply);
        foreach (var turn in new[] { price, hours })
        {
            Assert.Empty(turn.PendingActions);
            Assert.DoesNotContain("nháp", turn.Reply);
        }
    }

    // QA run E: with a draft open, repeating or correcting it updates the draft; the vehicle list call and a text-only answer
    // ("bạn cần đăng nhập") are turned into the draft; a reply naming a plate the user does not own is replaced
    [Fact]
    public async Task Repeating_or_correcting_an_open_draft_updates_it_and_made_up_plates_are_dropped()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(
            QueueLlm.Calls(("get_my_vehicles", "{}")), QueueLlm.Text("Đã soạn bản nháp."),
            QueueLlm.Text("Bạn cần đăng nhập để đặt chỗ."), QueueLlm.Text("Đã cập nhật bản nháp."),
            QueueLlm.Calls(("get_my_vehicles", "{}")), QueueLlm.Text("Đã cập nhật bản nháp."),
            QueueLlm.Text("Bạn muốn đặt xe nào (30G-123.45 hay 51K-999.88)?"));
        var say = Chat(orch);

        var first = (await say(BookingMultiTurnTests.Turn1)).PendingActions.Single().Reservation!;
        var repeated = (await say("51g-12345")).PendingActions.Single().Reservation!;
        var corrected = (await say("từ 5g đến 8g")).PendingActions.Single().Reservation!;
        var thanks = await say("cảm ơn nhé");

        foreach (var draft in new[] { first, repeated, corrected })
        {
            Assert.Equal(501, draft.LotId);
            Assert.Equal("51G-123.45", draft.PlateNumber);
            Assert.Equal(new DateTimeOffset(2026, 12, 2, 17, 0, 0, TimeSpan.FromHours(7)), draft.StartTime);
        }
        Assert.Equal([120, 120, 180], new[] { first, repeated, corrected }.Select(d => d.DurationMinutes));
        Assert.DoesNotContain("30G-123.45", thanks.Reply);
    }

    // QA 02/12 (J): the car/lot question is the server's own text (no "Rất tiếc"), and "thôi khỏi" ends the booking without the model
    [Fact]
    public async Task A_slot_question_is_asked_as_is_and_a_plain_drop_ends_the_booking()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")));
        var say = Chat(orch);

        var asked = await say("đặt chỗ ở bãi A từ 5g đến 7g tối nay");
        var dropped = await say("thôi khỏi");

        Assert.DoesNotContain("Rất tiếc", asked.Reply);
        Assert.Contains("51K-999.88", asked.Reply);
        Assert.Contains("17:00", asked.Reply);
        Assert.Contains("dừng đặt chỗ", dropped.Reply);
        Assert.Empty(dropped.PendingActions);
        Assert.Single(llm.Requests);   // the question ended turn 1 (N-33) and the drop never reached the model
    }

    // N-33 (live 03/12): after the server asked which car, a second round let the model copy a listed plate into a draft
    [Fact]
    public async Task A_car_question_ends_the_turn_before_the_model_picks_a_listed_plate()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")),
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501,"plate_number":"51K-999.88"}""")));

        var asked = await Chat(orch)("đặt chỗ ở bãi A từ 5g đến 7g tối nay");

        Assert.Empty(asked.PendingActions);
        Assert.Contains("51K-999.88", asked.Reply);   // the plate is offered as a choice, not drafted
        Assert.Single(llm.Requests);
    }

    // N-33 (live 03/12): the plate answering the car question went to find_my_car in every round instead of the draft
    [Fact]
    public async Task A_plate_answering_the_car_question_drafts_even_when_the_model_looks_for_the_car()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")),
            QueueLlm.Calls(("find_my_car", "{}")), QueueLlm.Text("Mình đã soạn bản nháp."));
        var say = Chat(orch);

        await say("đặt chỗ ở bãi A từ 5g đến 7g tối nay");
        var drafted = await say("xe 51K-999.88");

        Assert.Equal("51K-999.88", drafted.PendingActions.Single().Reservation!.PlateNumber);
    }

    [Fact]
    public async Task Asking_where_the_car_is_after_a_car_question_still_finds_the_car()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")),
            QueueLlm.Calls(("find_my_car", "{}")), QueueLlm.Text("Xe của bạn chưa gửi ở bãi nào."));
        var say = Chat(orch);

        await say("đặt chỗ ở bãi A từ 5g đến 7g tối nay");
        var found = await say("xe mình đang gửi ở bãi nào");

        Assert.Empty(found.PendingActions);
        Assert.Equal("Xe của bạn chưa gửi ở bãi nào.", found.Reply);
    }

    // N-33 review: an unknown booking id is not a question to end on; its next step has the model list the bookings first
    [Fact]
    public async Task An_unknown_booking_id_lets_the_model_list_the_bookings_in_the_same_turn()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(
            QueueLlm.Calls(("prepare_cancellation", """{"reservation_id":123456}""")),
            QueueLlm.Calls(("get_my_reservations", "{}")),
            QueueLlm.Text("Bạn muốn huỷ đặt chỗ nào trong danh sách trên?"));

        var turn = await Chat(orch)("huỷ đặt chỗ của tôi");

        Assert.Equal(3, llm.Requests.Count);
        Assert.Equal("Bạn muốn huỷ đặt chỗ nào trong danh sách trên?", turn.Reply);
    }

    // N-13: a reply the server put in place of the model's (slot question, empty answer) is written to history once, not twice
    [Theory]
    [InlineData("Rất tiếc, mình cần bạn chọn xe để đặt chỗ.")]
    [InlineData("")]
    public async Task A_server_reply_replacing_the_model_text_is_in_history_once(string modelText)
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, store, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text(modelText));

        var turn = await orch.ChatAsync(new ChatTurnInput("đặt chỗ ở bãi A từ 5g đến 7g tối nay", null, AssistantChannel.Text, null), CancellationToken.None);

        var history = store.Find(turn.ConversationId, "user001")!.Messages;
        Assert.Equal(turn.Reply, history[^1].Text);
        Assert.Single(history, m => m.Role == LlmRole.Assistant && m.ToolCalls.Count == 0);
    }

    // N-12: "bãi Bãi xe nhiều tầng A" is said once on screen and in history
    [Fact]
    public async Task A_doubled_lot_word_in_a_reply_is_said_once_in_reply_and_history()
    {
        var (orch, llm, store, _) = BuildOrchestrator();
        llm.Enqueue(QueueLlm.Text("Bạn có thể gửi ở bãi Bãi xe nhiều tầng A nhé."));

        var turn = await orch.ChatAsync(new ChatTurnInput("mình nên gửi xe ở đâu", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Equal("Bạn có thể gửi ở Bãi xe nhiều tầng A nhé.", turn.Reply);
        Assert.Equal(turn.Reply, store.Find(turn.ConversationId, "user001")!.Messages[^1].Text);
    }

    // QA 02/12: small talk "trợ lý AI của Smart Parking" → Navi of SPACEIN
    [Fact]
    public async Task The_old_brand_in_a_model_reply_becomes_SPACEIN()
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        llm.Enqueue(QueueLlm.Text("Mình là trợ lý AI của Smart Parking, mình giúp bạn tìm bãi đỗ."));

        var turn = await orch.ChatAsync(new ChatTurnInput("bạn là ai vậy", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Equal("Mình là Navi, trợ lý của SPACEIN, mình giúp bạn tìm bãi đỗ.", turn.Reply);
    }

    // Review r1: the old brand is fixed in prose, never inside an email, a domain or a link
    [Theory]
    [InlineData("Mình là trợ lý AI của Smart Parking.", "Mình là Navi, trợ lý của SPACEIN.")]
    [InlineData("Liên hệ support@smartparking.vn hoặc https://smartparking.vn/help", "Liên hệ support@smartparking.vn hoặc https://smartparking.vn/help")]
    [InlineData("Ứng dụng Smart Parking có vé tháng.", "Ứng dụng SPACEIN có vé tháng.")]
    public void The_brand_fix_leaves_addresses_alone(string reply, string expected) => Assert.Equal(expected, ReplyGuard.WithBrand(reply));

    // Review r1: a turn that also looked up Backend data keeps the model's words (they may answer another part of the message)
    [Fact]
    public void A_question_replaces_the_reply_only_when_every_tool_of_the_turn_asked()
    {
        var question = ToolResult.Error(ToolCallRepair.VehicleChoiceNeeded, "bạn muốn đặt chỗ cho xe nào?");

        Assert.Equal("Bạn muốn đặt chỗ cho xe nào?", ReplyGuard.QuestionReply([question]));
        Assert.Null(ReplyGuard.QuestionReply([ToolResult.Ok(new { lots = 1 }), question]));
    }

    // Review G-b: the open draft's car is not a made-up plate once its tool result has left the trimmed history
    [Fact]
    public async Task The_open_drafts_plate_is_known_after_the_history_is_trimmed()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry),
            options: new AssistantOptions { SupportContact = "1900 1234", MaxHistoryMessages = 1 });
        const string reminder = "Bản nháp cho xe 51G-123.45 đang chờ bạn bấm Xác nhận.";
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp đã sẵn sàng."), QueueLlm.Text(reminder));
        var say = Chat(orch);

        Assert.Single((await say(BookingMultiTurnTests.Turn1)).PendingActions);
        Assert.Equal(reminder, (await say("nhắc lại giúp mình")).Reply);
    }

    /// <summary>Drafting backend that records every real booking call instead of making it.</summary>
    private static IParkingBackendClient RecordingBackend(List<ReservationRequest> booked, params VehicleInfo[] vehicles) =>
        StubBackend.Over(DraftingBackend(vehicles),
            (nameof(IParkingBackendClient.CreateReservationAsync), args =>
            {
                booked.Add((ReservationRequest)args![1]!);
                return Task.FromResult(BackendResult<ReservationInfo>.Fail("TEST_ONLY", "recorded"));
            }));

    // Re-review r1 (stale draft): "đổi sang 8h tối" replaces the 17:00 card; tapping the old card says so and never books
    [Fact]
    public async Task A_corrected_draft_replaces_the_old_card_which_can_no_longer_book()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var booked = new List<ReservationRequest>();
        var (orch, llm, _, _) = BuildOrchestrator(RecordingBackend(booked, BookingMultiTurnTests.Camry));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."),
            QueueLlm.Text("Bạn muốn đổi giờ?"), QueueLlm.Text("Bản nháp 20:00."));
        var say = Chat(orch);

        var first = await say(BookingMultiTurnTests.Turn1);
        var second = await say("đổi sang 8h tối nhé");
        var old = first.PendingActions.Single();
        var fresh = second.PendingActions.Single();

        Assert.Equal(20, fresh.Reservation!.StartTime.Hour);
        var tapOld = await orch.ResolvePendingActionAsync(first.ConversationId, old.Id, true, CancellationToken.None);
        Assert.Equal(ActionResolutionStatus.Expired, tapOld.Status);
        Assert.Contains("đã được thay bằng bản mới", tapOld.Message);
        Assert.Empty(booked);
        await orch.ResolvePendingActionAsync(first.ConversationId, fresh.Id, true, CancellationToken.None);
        Assert.Equal(20, booked.Single().StartTime.Hour);
    }

    // Re-review r1: a second car booked alongside keeps both cards open
    [Fact]
    public async Task Drafts_for_two_different_cars_both_stay_open()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var booked = new List<ReservationRequest>();
        var (orch, llm, _, _) = BuildOrchestrator(RecordingBackend(booked, BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp xe xăng."),
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501,"plate_number":"51K-999.88","start_time":"2026-12-02T17:00","duration_minutes":120}""")),
            QueueLlm.Text("Bản nháp xe điện."));
        var say = Chat(orch);

        var turn1 = await say(BookingMultiTurnTests.Turn1);
        var (first, id) = (turn1.PendingActions.Single(), turn1.ConversationId);
        var second = (await say("đặt thêm cho xe 51K-999.88 cùng giờ ở bãi A")).PendingActions.Single();
        Assert.Equal("51K-999.88", second.Reservation!.PlateNumber);

        await orch.ResolvePendingActionAsync(id, first.Id, true, CancellationToken.None);
        await orch.ResolvePendingActionAsync(id, second.Id, true, CancellationToken.None);
        Assert.Equal(["51G-123.45", "51K-999.88"], booked.Select(b => b.PlateNumber));
    }

    // Re-review S2: "cả xe 30A-678.90 nữa" adds a car; the server redoes the draft for it and both cards stay confirmable
    [Fact]
    public async Task Another_car_added_to_the_draft_keeps_both_cards()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var booked = new List<ReservationRequest>();
        var vios = BookingMultiTurnTests.Vios with { PlateNumber = "30A-678.90" };
        var (orch, llm, _, _) = BuildOrchestrator(RecordingBackend(booked, BookingMultiTurnTests.Camry, vios));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501,"plate_number":"51G-123.45"}""")), QueueLlm.Text("Bản nháp xe 51G."),
            QueueLlm.Text("Bạn muốn thêm xe?"), QueueLlm.Text("Bản nháp xe 30A."));
        var say = Chat(orch);

        var turn1 = await say(BookingMultiTurnTests.Turn1);
        var second = (await say("cả xe 30A-678.90 nữa")).PendingActions.Single();
        Assert.Equal("30A-678.90", second.Reservation!.PlateNumber);

        await orch.ResolvePendingActionAsync(turn1.ConversationId, turn1.PendingActions.Single().Id, true, CancellationToken.None);
        await orch.ResolvePendingActionAsync(turn1.ConversationId, second.Id, true, CancellationToken.None);
        Assert.Equal(["51G-123.45", "30A-678.90"], booked.Select(b => b.PlateNumber));
    }

    // Re-review r1: the same car at an overlapping time is a replacement even without correction words
    [Fact]
    public async Task The_same_car_at_an_overlapping_time_replaces_the_old_draft()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var booked = new List<ReservationRequest>();
        var (orch, llm, _, _) = BuildOrchestrator(RecordingBackend(booked, BookingMultiTurnTests.Camry));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."),
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":502,"start_time":"2026-12-02T18:00","duration_minutes":120}""")),
            QueueLlm.Text("Bản nháp bãi B."));
        var say = Chat(orch);

        var first = await say(BookingMultiTurnTests.Turn1);
        await say("cho mình bãi B từ 6h tối 2 tiếng luôn nha");

        var tapOld = await orch.ResolvePendingActionAsync(first.ConversationId, first.PendingActions.Single().Id, true, CancellationToken.None);
        Assert.Equal(ActionResolutionStatus.Expired, tapOld.Status);
        Assert.Empty(booked);
    }

    // QA r4 (live 03/12): the model drafted, then called prepare_reservation again without the end; the user's "19h-21h" was
    // dropped in that second round and Navi asked "đến mấy giờ" although the user had typed it
    [Fact]
    public async Task A_second_draft_call_in_the_turn_keeps_the_hours_the_user_typed()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")),
            QueueLlm.Calls(("prepare_reservation", """{"lot_id":501,"start_time":"2026-12-03T19:00","plate_number":"51G-123.45"}""")),
            QueueLlm.Text("Bản nháp đã sẵn sàng."));

        var turn = await Chat(orch)("đặt chỗ bãi xe nhiều tầng A tối mai 19h-21h cho xe 51G-123.45");

        Assert.DoesNotContain("mấy giờ", turn.Reply);
        Assert.NotEmpty(turn.PendingActions);
        Assert.All(turn.PendingActions, p => Assert.Contains("21:00 03/12/2026", p.Summary));
        Assert.DoesNotContain(turn.ToolCalls, t => t.Status == "error");
    }

    // Sprint 6 consent (Booking 400 POLICY_NOT_ACCEPTED): say why, point to the lot's booking page, keep the draft for "đặt lại";
    // nothing here accepts the policy for the user
    [Fact]
    public async Task A_lot_policy_not_accepted_points_to_the_booking_page_and_keeps_the_draft()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var backend = StubBackend.Over(DraftingBackend(BookingMultiTurnTests.Camry),
            (nameof(IParkingBackendClient.CreateReservationAsync), _ => Task.FromResult(BackendResult<ReservationInfo>.Fail(
                PendingActionExecutor.PolicyNotAccepted, "Vui lòng đọc và đồng ý chính sách bãi đỗ trước khi đặt chỗ."))),
            (nameof(IParkingBackendClient.GetParkingLotAsync), _ => Task.FromResult<ParkingLotInfo?>(BookingMultiTurnTests.LotA)));
        var (orch, llm, _, _) = BuildOrchestrator(backend);
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));
        var say = Chat(orch);

        var first = await say(BookingMultiTurnTests.Turn1);
        Assert.True(first.PendingActions.Count == 1, first.Reply);
        var draft = first.PendingActions.Single();
        var tapped = await orch.ResolvePendingActionAsync(first.ConversationId, draft.Id, true, CancellationToken.None);
        var again = await say("đặt lại");

        Assert.Equal(ActionResolutionStatus.Failed, tapped.Status);
        Assert.True(tapped.ErrorCode == PendingActionExecutor.PolicyNotAccepted, $"{tapped.Status}: {tapped.Message}");
        Assert.Contains("đồng ý chính sách", tapped.Message);
        Assert.Contains(tapped.Actions!, a => a.Type == "open_lot_policy" && a.LotCode == BookingMultiTurnTests.LotA.Code);
        Assert.Equal(draft.Id, again.PendingActions.Single().Id);
    }

    // QA 02/12: Booking refuses a new booking while an unpaid hold exists; Navi names the hold, offers its payment card and a
    // cancellation draft (never cancels by itself) and keeps the booking draft for "đặt lại"
    [Fact]
    public async Task An_unpaid_hold_is_named_with_pay_and_cancel_options_and_the_draft_is_kept()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var hold = new ReservationInfo(77, "51G-123.45", 501, "Bãi xe nhiều tầng A", "A-01", BookingMultiTurnTests.Now.AddHours(3),
            BookingMultiTurnTests.Now.AddHours(5), BookingMultiTurnTests.Now.AddMinutes(10), ReservationStatus.PendingPayment, false, 40000m)
            { Code = "RES-20261202-000009" };
        var cancelled = 0;
        var backend = StubBackend.Over(DraftingBackend(BookingMultiTurnTests.Camry),
            (nameof(IParkingBackendClient.CreateReservationAsync), _ => Task.FromResult(BackendResult<ReservationInfo>.Fail(
                PendingActionExecutor.ActiveReservationExists, "Bạn đang có một lượt giữ chỗ chưa hoàn tất thanh toán. Vui lòng thanh toán hoặc hủy trước khi đặt lượt mới."))),
            (nameof(IParkingBackendClient.GetUserReservationsAsync), _ => Task.FromResult<IReadOnlyList<ReservationInfo>>([hold])),
            (nameof(IParkingBackendClient.PreviewCancellationAsync), _ => Task.FromResult(BackendResult<CancellationQuote>.Ok(
                new CancellationQuote(hold, 0, 0m, "Lượt chưa thanh toán nên không có tiền hoàn.")))),
            (nameof(IParkingBackendClient.CancelReservationAsync), _ => { cancelled++; return Task.FromResult(BackendResult<CancellationQuote>.Fail("X", "x")); }));
        var (orch, llm, _, _) = BuildOrchestrator(backend);
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));
        var say = Chat(orch);

        var first = await say(BookingMultiTurnTests.Turn1);
        Assert.True(first.PendingActions.Count == 1, first.Reply);
        var draft = first.PendingActions.Single();
        var tapped = await orch.ResolvePendingActionAsync(first.ConversationId, draft.Id, true, CancellationToken.None);
        var again = await say("đặt lại");

        Assert.Equal(ActionResolutionStatus.Failed, tapped.Status);
        Assert.Equal(PendingActionExecutor.ActiveReservationExists, tapped.ErrorCode);
        foreach (var part in new[] { "RES-20261202-000009", "Bãi xe nhiều tầng A", "40.000", "Xác nhận ở bản nháp huỷ", "đặt lại" })
            Assert.Contains(part, tapped.Message);
        Assert.Contains(tapped.Actions!, a => a.Type == "open_payment" && a.Detail == "RES-20261202-000009");
        var cancelDraft = Assert.Single(tapped.PendingActions!);
        Assert.Equal(PendingActionKind.CancelReservation, cancelDraft.Kind);
        Assert.Equal(77, cancelDraft.ReservationId);
        Assert.Equal(0, cancelled);
        Assert.Contains(again.PendingActions, p => p.Id == draft.Id);
    }

    [Fact]
    public async Task An_unpaid_hold_that_cannot_be_found_keeps_bookings_message_and_the_retry_hint()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        const string booking = "Bạn đang có một lượt giữ chỗ chưa hoàn tất thanh toán. Vui lòng thanh toán hoặc hủy trước khi đặt lượt mới.";
        var backend = StubBackend.Over(DraftingBackend(BookingMultiTurnTests.Camry),
            (nameof(IParkingBackendClient.CreateReservationAsync), _ => Task.FromResult(BackendResult<ReservationInfo>.Fail(
                PendingActionExecutor.ActiveReservationExists, booking))),
            (nameof(IParkingBackendClient.GetUserReservationsAsync), _ => Task.FromResult<IReadOnlyList<ReservationInfo>>([])));
        var (orch, llm, _, _) = BuildOrchestrator(backend);
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501}""")), QueueLlm.Text("Bản nháp 17:00."));

        var first = await Chat(orch)(BookingMultiTurnTests.Turn1);
        Assert.True(first.PendingActions.Count == 1, first.Reply);
        var tapped = await orch.ResolvePendingActionAsync(first.ConversationId, first.PendingActions.Single().Id, true, CancellationToken.None);

        Assert.Contains(booking, tapped.Message);
        Assert.Contains("đặt lại", tapped.Message);
        Assert.Empty(tapped.Actions!);
        Assert.True(tapped.PendingActions is null or { Count: 0 });
    }

    // Staff review 03/12 (S3): a draft whose start has passed is not kept, and an unknown lot gets no page promise
    [Fact]
    public async Task A_past_draft_is_not_kept_and_an_unknown_lot_gets_no_page_promise()
    {
        using var clock = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var lotsGone = false;
        var drafting = DraftingBackend(BookingMultiTurnTests.Camry);
        var backend = StubBackend.Over(drafting,
            (nameof(IParkingBackendClient.CreateReservationAsync), _ => Task.FromResult(BackendResult<ReservationInfo>.Fail(
                PendingActionExecutor.PolicyNotAccepted, "Vui lòng đọc và đồng ý chính sách bãi đỗ trước khi đặt chỗ."))),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => lotsGone
                ? Task.FromResult<IReadOnlyList<ParkingLotInfo>>([])
                : drafting.GetParkingLotsAsync(CancellationToken.None)));
        var (orch, llm, _, _) = BuildOrchestrator(backend);
        llm.Enqueue(QueueLlm.Calls(("prepare_reservation", """{"lot_id":501,"start_time":"2026-12-02T10:05","duration_minutes":60}""")), QueueLlm.Text("Bản nháp."));
        var first = await Chat(orch)("đặt bãi A lúc 10h05 sáng nay 1 tiếng xe 51G-123.45");
        Assert.True(first.PendingActions.Count == 1, first.Reply);
        var draft = first.PendingActions.Single();

        lotsGone = true;
        using var later = VietnamTime.TravelTo(BookingMultiTurnTests.Now.AddMinutes(10));   // start 10:05 passed, draft TTL (15 min) not
        var tapped = await orch.ResolvePendingActionAsync(first.ConversationId, draft.Id, true, CancellationToken.None);

        Assert.True(tapped.ErrorCode == PendingActionExecutor.PolicyNotAccepted, $"{tapped.Status}: {tapped.Message}");
        Assert.Null(tapped.PendingActions);
        Assert.Empty(tapped.Actions!);
        Assert.DoesNotContain("mở trang", tapped.Message);
    }

    [Fact]
    public async Task Guest_sign_in_hints_run_before_did_you_mean_while_signed_in_users_resolve_unique_lots()
    {
        var (orch, llm, _, user) = BuildOrchestrator(BookingMultiTurnTests.Backend(), userId: null);

        var booking = await orch.ChatAsync(new ChatTurnInput("dat cho bai nhieu tang a toi mai 7g-9g", null, AssistantChannel.Text, null), CancellationToken.None);
        var signIn = await orch.ChatAsync(new ChatTurnInput("đăng nhập ở đâu vậy", null, AssistantChannel.Text, null), CancellationToken.None);
        var plate = await orch.ChatAsync(new ChatTurnInput("xe của tôi là biển số gì", null, AssistantChannel.Text, null), CancellationToken.None);
        var pass = await orch.ChatAsync(new ChatTurnInput("gói vé tháng của tôi hết hạn khi nào", null, AssistantChannel.Text, null), CancellationToken.None);

        Assert.Equal(GuestBooking.Reply, booking.Reply);
        Assert.True(booking.ReplyIsSynthetic);
        Assert.Empty(booking.Actions);
        Assert.Equal(GuestBooking.SignInReply, signIn.Reply);
        Assert.True(signIn.ReplyIsSynthetic);
        Assert.Equal(GuestBooking.AccountReply, plate.Reply);
        Assert.Equal(GuestBooking.AccountReply, pass.Reply);

        user.UserId = "user001";
        // Plain-text reply to a booking request triggers StartedReservation, so a second LLM round runs after prepare_reservation.
        llm.Enqueue(QueueLlm.Text("Bạn muốn đặt cho xe nào?"), QueueLlm.Text("Tài khoản của bạn chưa có xe nào."));
        var signedIn = await orch.ChatAsync(new ChatTurnInput("dat cho bai nhieu tang a toi mai 7g-9g", null, AssistantChannel.Text, null), CancellationToken.None);
        Assert.DoesNotContain("Ý bạn là", signedIn.Reply);
        Assert.NotEmpty(llm.Requests);
        Assert.Contains("tầng A", llm.Requests[0].Messages.Last(m => m.IsUserText).Text!);
    }

    // QA r3: a signed-in booking turn answered in plain text starts prepare_reservation; non-booking turns keep plain text.
    [Fact]
    public async Task A_plain_text_booking_reply_starts_a_reservation_while_non_bookings_keep_text()
    {
        using var _ = VietnamTime.TravelTo(BookingMultiTurnTests.Now);
        var (orch, llm, _, _) = BuildOrchestrator(DraftingBackend(BookingMultiTurnTests.Camry, BookingMultiTurnTests.Vf8));
        llm.Enqueue(
            QueueLlm.Text("Bạn muốn đặt xe nào?"), QueueLlm.Text("Đã soạn bản nháp."),
            QueueLlm.Text("Bạn muốn đổi sang mấy giờ?"), QueueLlm.Text("Đã cập nhật bản nháp."),
            QueueLlm.Text("Dạ, mức giá niêm yết theo giờ của bãi ạ."));
        var say = Chat(orch);

        var first = (await say("đặt bãi xe nhiều tầng A xe 51G-123.45 tối mai 19h, đặt 2 tiếng")).PendingActions.Single().Reservation!;
        var updated = (await say("đổi thành 20h đến 22h")).PendingActions.Single().Reservation!;
        var nonBooking = await say("bãi này đắt thế");

        Assert.Equal(501, first.LotId);
        Assert.Equal("51G-123.45", first.PlateNumber);
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 19, 0, 0, TimeSpan.FromHours(7)), first.StartTime);
        Assert.Equal(120, first.DurationMinutes);

        Assert.Equal(501, updated.LotId);
        Assert.Equal("51G-123.45", updated.PlateNumber);
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 20, 0, 0, TimeSpan.FromHours(7)), updated.StartTime);
        Assert.Equal(120, updated.DurationMinutes);

        Assert.Empty(nonBooking.PendingActions);
        Assert.Empty(nonBooking.ToolCalls);
        Assert.Equal("Dạ, mức giá niêm yết theo giờ của bãi ạ.", nonBooking.Reply);
    }

    [Fact]
    public async Task Policy_question_answered_without_the_policy_tool_is_routed_to_it()
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        llm.Enqueue(
            QueueLlm.Text("Mình chỉ hỗ trợ các vấn đề về bãi đỗ xe."),
            QueueLlm.Text("Xe được vào sớm nhất 15 phút trước giờ bắt đầu."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("được đến sớm bao nhiêu phút trước giờ đặt", null, AssistantChannel.Text, null),
            CancellationToken.None);

        Assert.Equal(["get_parking_policies"], res.ToolCalls.Select(c => c.Name));
        Assert.NotNull(res.ToolCalls[0].Repair);
        Assert.Contains("15 phút", res.Reply);
        var rawJson = new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        Assert.Contains(llm.Requests[1].Messages, m =>
            m.Role == LlmRole.Tool
            && m.ToolName == "get_parking_policies"
            && (m.ToolResult?.ToJsonString(rawJson) ?? "").Contains("15 phút trước giờ bắt đầu"));
    }

    [Fact]
    public async Task Question_the_policies_do_not_cover_keeps_the_model_reply()
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        llm.Enqueue(QueueLlm.Text("Chiều nay mình không biết thời tiết."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("Chiều nay trời có mưa không?", null, AssistantChannel.Text, null),
            CancellationToken.None);

        Assert.Empty(res.ToolCalls);
        Assert.Equal("Chiều nay mình không biết thời tiết.", res.Reply);
        Assert.Single(llm.Requests);
    }

    [Fact]
    public async Task Invented_overnight_fee_on_a_policy_turn_is_replaced()
    {
        var (orch, llm, store, _) = BuildOrchestrator();
        llm.Enqueue(
            QueueLlm.Calls(("get_parking_policies", """{"topic":"overnight"}""")),
            QueueLlm.Text("Phí qua đêm là 50.000đ mỗi đêm bạn nhé."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("phí qua đêm bao nhiêu?", null, AssistantChannel.Text, null),
            CancellationToken.None);

        Assert.True(res.ReplyIsSynthetic);
        Assert.DoesNotContain("50.000", res.Reply);
        Assert.Contains("tuỳ từng bãi", res.Reply);
        Assert.Equal(res.Reply, store.Find(res.ConversationId, "user001")!.Messages[^1].Text);
    }

    [Fact]
    public async Task A_policy_figure_from_the_document_is_kept()
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        llm.Enqueue(
            QueueLlm.Calls(("get_parking_policies", """{"topic":"pricing"}""")),
            QueueLlm.Text("Giá sau khi tăng không vượt quá 150% giá gốc."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("giờ cao điểm tăng giá tối đa bao nhiêu?", null, AssistantChannel.Text, null),
            CancellationToken.None);

        Assert.Equal("Giá sau khi tăng không vượt quá 150% giá gốc.", res.Reply);
        Assert.False(res.ReplyIsSynthetic);
    }

    [Fact]
    public async Task A_reply_with_no_topic_tool_is_not_checked()
    {
        var (orch, llm, _, _) = BuildOrchestrator();
        llm.Enqueue(QueueLlm.Text("Bạn gửi 2 tiếng nhé."));

        var res = await orch.ChatAsync(
            new ChatTurnInput("cảm ơn", null, AssistantChannel.Text, null),
            CancellationToken.None);

        Assert.Empty(res.ToolCalls);
        Assert.Equal("Bạn gửi 2 tiếng nhé.", res.Reply);
        Assert.False(res.ReplyIsSynthetic);
    }
}
