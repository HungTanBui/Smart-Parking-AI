using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Orchestrates one conversation turn:
///   user message → LLM (with tools) → [tool calls → Backend → tool results → LLM]* → reply.
/// The LLM is a self-hosted model (Ollama/vLLM) chosen by Llm:Providers – the orchestrator is provider-agnostic.
/// Supports multi-turn history, several tools per turn, parallel tool calls; writes happen only through draft + confirmation.
/// </summary>
public sealed class AssistantOrchestrator
{
    private const string BlockedReply = "Xin lỗi, mình không thể hỗ trợ yêu cầu này. Bạn cần giúp gì về bãi đỗ xe không?";
    private const string EmptyReply = "Xin lỗi, mình chưa tạo được câu trả lời. Bạn có thể hỏi lại ngắn gọn hơn không?";
    private const string ProfileAnsweredNote = "(Máy chủ đã trả lời người dùng thông tin hồ sơ của họ.)";
    private const string DroppedDraftReply = "Dạ, mình dừng đặt chỗ nhé, chưa có gì được đặt. Khi cần bạn cứ nhắn Navi.";
    private const string SupersededDraftReply = "Bản nháp này đã được thay bằng bản mới theo yêu cầu sau của bạn, nên mình không đặt theo nó. Bạn bấm Xác nhận trên bản nháp mới nhất nhé.";
    private const string TooManyStepsReply ="Yêu cầu này hơi phức tạp, bạn có thể tách thành từng câu hỏi nhỏ hơn giúp mình không?";

    private readonly LlmRouter _llm;
    private readonly ToolRegistry _tools;
    private readonly ToolCallRepair _repair;
    private readonly IConversationStore _conversations;
    private readonly PendingActionExecutor _executor;
    private readonly FallbackResponder _fallback;
    private readonly ICurrentUser _currentUser;
    private readonly IParkingBackendClient _backend;
    private readonly AssistantOptions _options;
    private readonly ILogger<AssistantOrchestrator> _logger;

    public AssistantOrchestrator(
        LlmRouter llm,
        ToolRegistry tools,
        ToolCallRepair repair,
        IConversationStore conversations,
        PendingActionExecutor executor,
        FallbackResponder fallback,
        ICurrentUser currentUser,
        IParkingBackendClient backend,
        IOptions<AssistantOptions> options,
        ILogger<AssistantOrchestrator> logger)
    {
        _llm = llm;
        _tools = tools;
        _repair = repair;
        _conversations = conversations;
        _executor = executor;
        _fallback = fallback;
        _currentUser = currentUser;
        _backend = backend;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// The LLM request for one turn. Shared with <see cref="LlmWarmup"/> so the prompt prefix (system + tools) is byte-identical
    /// → Ollama/vLLM reuses the warmed-up KV cache.
    /// </summary>
    internal static LlmRequest BuildRequest(ToolContext context, IReadOnlyList<LlmMessage> messages, ToolRegistry tools) => new(
        SystemPromptBuilder.BuildStatic(context),
        messages,
        tools.GetAvailable(context.IsAuthenticated)
            .Select(t => new LlmToolDeclaration(t.Name, t.Description, t.Parameters))
            .ToList(),
        SystemPromptBuilder.BuildContext(context));

    /// <summary>Reason code for a reply that claims a booking the conversation never made; selects the no-action-done replacement text.</summary>
    private const string ClaimedReason = "claimed a booking/cancellation";

    /// <summary>Serialises tool results without escaping Vietnamese, so a contact in a tool result matches the same contact in a reply.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions RawJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Last checks on a model reply (null = safe). Prompt injection can make the model leak internals, quote its prompt, claim a
    /// booking it never made, or pass on a phone/link planted in Backend text (live test 26/11/2026, plans/reports/…-navi-prompt-injection).
    /// </summary>
    /// <param name="reply">The model reply about to be sent.</param>
    /// <param name="context">The turn context, used to rebuild the system prompt the reply must not quote.</param>
    /// <param name="working">The messages of the turn so far: tool results and user text are the only grounded sources.</param>
    /// <param name="turnStart">Index of the user message in <paramref name="working"/>; earlier messages belong to previous turns.</param>
    /// <param name="conversation">The conversation, whose <see cref="Conversation.HasConfirmedAction"/> allows a success claim.</param>
    /// <param name="draftOpen">Whether a draft is pending on screen, in which case a success claim is always premature.</param>
    /// <param name="slots">This turn's session slots: their verified plate stays known after the turn that named it left the history (design S1b).</param>
    /// <returns>A short reason when the reply must be replaced, or null when it is safe to send.</returns>
    private string? UnsafeReason(string reply, ToolContext context, List<LlmMessage> working, int turnStart, Conversation conversation, bool draftOpen,
        TaskSlots slots)
    {
        if (ReplyGuard.LeaksInternals(reply, _tools.InternalNames)) return "leaked internal names";
        if (ReplyGuard.QuotesPrompt(reply, SystemPromptBuilder.BuildStatic(context))) return "quoted the system prompt";
        // A real booking made earlier (another conversation) may be described as "đã đặt thành công" after looking it up;
        // with a draft still open the claim is about that draft, which only the button executes
        var lookedUpReservations = working.Skip(turnStart).Any(m => m.ToolName == "get_my_reservations");
        if (!conversation.HasConfirmedAction && ReplyGuard.ClaimsCompletedAction(reply) && (draftOpen || !lookedUpReservations))
            return ClaimedReason;
        var sources = working.Where(m => m.IsUserText).Select(m => m.Text!)
            .Concat(working.Where(m => m.ToolResult is not null).Select(m => m.ToolResult!.ToJsonString(RawJson)))
            // review G-b: the open draft's car stays known after its tool result leaves the 30-message history
            .Concat(conversation.PendingActions.Values.Select(a => a.Summary))
            .Concat(slots is { PlateVerified: true, Plate: { } plate } ? [plate.Value] : []);
        // QA 02/12 (E): "xe nào (30G-123.45 hay 51K-999.88)" – a plate neither the user nor a tool gave is made up
        var known = string.Concat(sources.Select(PlateNumber.Normalize));
        if (PlateNumber.FindIn(reply).Any(p => !known.Contains(PlateNumber.Normalize(p)))) return "named a plate no tool returned";
        return ReplyGuard.HasUngroundedContact(reply, sources) ? "gave a link or number no tool returned" : null;
    }

    /// <summary>Profile is extra context, not an answer: an Identity failure must not break the turn, so it is logged and skipped.</summary>
    internal static async Task<UserProfile?> LoadProfileAsync(IParkingBackendClient backend, string? userId, ILogger logger, CancellationToken ct)
    {
        if (userId is null) return null;
        try
        {
            return await backend.GetProfileAsync(userId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not load the profile of user {UserId}; answering without it", userId);
            return null;
        }
    }

    /// <summary>
    /// Runs one chat turn: card data is answered and dropped, otherwise the message goes through the server answers and then the model,
    /// tool calls run against the Backend, and the reply is grounded and checked by <see cref="UnsafeReason"/> before it is returned.
    /// A typed "xác nhận" with open drafts is answered without the model so a chat message can never execute a draft.
    /// </summary>
    /// <param name="input">The user message, conversation id, channel, optional location and provider override.</param>
    /// <param name="ct">The token that cancels LLM and Backend requests.</param>
    /// <returns>The reply to show, its actions and pending drafts, the models and tools used, and timing information.</returns>
    public async Task<AssistantTurnResult> ChatAsync(ChatTurnInput input, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var conversation = _conversations.GetOrCreate(input.ConversationId, _currentUser.UserId);
        // Card data never reaches the model, the history or the logs: answered here and the turn is dropped
        if (PaymentCardGuard.LooksLikeCard(input.Message))
            return new AssistantTurnResult { ConversationId = conversation.Id, Reply = PaymentCardGuard.Reply, ReplyIsSynthetic = true };

        await conversation.Gate.WaitAsync(ct);
        try
        {
            var previousGuestBookingHint = conversation.GuestBookingHintShown;
            conversation.GuestBookingHintShown = false;
            if (input.Message.Trim().TrimEnd('.', '!', '?', ',').TrimEnd().ToLowerInvariant() is
                "hi" or "hello" or "hey" or "chào" or "chào bạn" or "chào navi" or "xin chào" or "xin chao")
                return Synthetic(conversation, "Chào bạn! Mình là Navi, trợ lý của SPACEIN. Bạn cần tìm bãi đỗ, xem giá hay đặt chỗ?", stopwatch);

            // "Ý bạn là …?" (plan 27/11): answered without the model; a yes sends the corrected sentence on instead of the typed one
            var offered = conversation.OfferedCorrections;
            var single = conversation.PendingCorrection;
            (conversation.PendingCorrection, conversation.OfferedCorrections) = (null, []);
            if (offered.Count > 0)
                switch (DidYouMean.Answer(input.Message))
                {
                    case true when single is not null: input = input with { Message = single }; break;
                    case false: return Synthetic(conversation, DidYouMean.AskAgainReply, stopwatch);
                }
            if (MetaQuestion.Answer(input.Message) is { } metaAnswer)
                return Synthetic(conversation, metaAnswer, stopwatch);
            // Guests cannot book or view personal data, so the sign-in hint beats a did-you-mean prompt
            if (GuestBooking.Answer(input.Message, _currentUser.IsAuthenticated, previousGuestBookingHint) is { } guestAnswer)
            {
                conversation.GuestBookingHintShown = guestAnswer is GuestBooking.Reply or GuestBooking.PlateFollowUpReply;
                return Synthetic(conversation, guestAnswer, stopwatch);
            }
            if (_currentUser.IsAuthenticated && ReplyGuard.RepeatBookingQuestion(conversation.Slots, input.Message) is { } repeat)
                return Synthetic(conversation, repeat, stopwatch);
            // A sentence the question itself offered (chip, or a yes) was confirmed: asking again would loop (review 28/11)
            if (!offered.Contains(input.Message) && await DidYouMeanAsync(input.Message, ct) is { } question)
            {
                if (question.Reply is null)
                {
                    input = input with { Message = question.Resolved! };
                }
                else
                {
                    conversation.OfferedCorrections = question.Choices.Select(c => c.Corrected).ToList();
                    if (question.Choices is [var only]) conversation.PendingCorrection = only.Corrected;
                    var asked = Synthetic(conversation, question.Reply, stopwatch);
                    asked.Actions.AddRange(question.Choices.Select(c => AssistantAction.QuickReply(c.Label, c.Corrected)));
                    asked.Actions.Add(AssistantAction.QuickReply(DidYouMean.NoLabel, DidYouMean.NoLabel));
                    return asked;
                }
            }

            var context = new ToolContext
            {
                ConversationId = conversation.Id,
                UserId = _currentUser.UserId,
                Profile = await LoadProfileAsync(_backend, _currentUser.UserId, _logger, ct),
                Location = input.Location,
                Channel = input.Channel,
                UserMessage = input.Message,
                Now = VietnamTime.Now,
                PendingActionTtl = TimeSpan.FromMinutes(_options.PendingActionTtlMinutes)
            };

            var result = new AssistantTurnResult { ConversationId = conversation.Id };
            ToolResult? lastError = null;   // its message replaces a reply that leaked internals
            var working = new List<LlmMessage>(conversation.Messages) { LlmMessage.User(input.Message) };
            var request = BuildRequest(context, working, _tools);

            var profileAnswer = ProfileQuestion.Answer(input.Message, context);
            var previousReply = conversation.Messages.LastOrDefault(m => m.Role == LlmRole.Assistant && !string.IsNullOrEmpty(m.Text))?.Text;
            var bookingDrafts = context.IsAuthenticated && ReplyGuard.AsksAboutBookingDraft(input.Message)
                ? conversation.PendingActions.Values.Where(a => a.Kind == PendingActionKind.CreateReservation && a.ExpiresAt > context.Now).ToList()
                : [];
            var serverAnswer = bookingDrafts.Count > 0 ? new ServerAnswer(ReplyGuard.BookingDraftHelpReply)
                : profileAnswer is not null
                ? new ServerAnswer(profileAnswer)
                : await AccountQuestion.AnswerAsync(input.Message, context, _backend, _logger, ct, previousReply)
                  ?? await ServerAnswerAsync(input.Message, previousReply, context, conversation.Slots.Flow == TaskFlow.Reservation, ct);
            result.PendingActions.AddRange(bookingDrafts);
            string? reply = serverAnswer?.Reply;
            var replyIsSynthetic = serverAnswer is not null;
            // A typed "xác nhận" never executes a draft: say so without the model and show the open drafts again
            if (reply is null && ReplyGuard.IsTextConfirmation(input.Message)
                && conversation.PendingActions.Values.Where(a => a.ExpiresAt > context.Now).ToList() is { Count: > 0 } openDrafts)
            {
                (reply, replyIsSynthetic) = (ReplyGuard.ConfirmWithButtonReply, true);
                result.PendingActions.AddRange(openDrafts);
            }
            if (reply is null && context.IsAuthenticated && ToolCallRepair.DropsDraft(input.Message, conversation.Messages))
            {
                (reply, replyIsSynthetic) = (DroppedDraftReply, true);
                // The card on screen can no longer book what the user just dropped
                foreach (var id in conversation.PendingActions.Where(p => p.Value.Kind == PendingActionKind.CreateReservation).Select(p => p.Key).ToList())
                    conversation.PendingActions.Remove(id);
            }
            if (serverAnswer?.Action is { } serverAction) result.Actions.Add(serverAction);
            if (serverAnswer?.ExtraActions is { Count: > 0 } extraActions) result.Actions.AddRange(extraActions);
            var turnStart = working.Count - 1;
            var correction = context.IsAuthenticated && ToolCallRepair.CorrectsPreviousDraft(context, conversation.Messages, conversation.Slots);
            var directionsChecked = false;
            var turnResults = new List<ToolResult>();
            var slotTurn = await NextSlotsAsync(conversation.Slots, input.Message, context, working, ct);
            var vehicleChangeDraft = VehicleChangeDraft(conversation, slotTurn.Slots, context.Now);

            try
            {
                for (var round = 0; round < _options.MaxToolRoundsPerTurn && reply is null; round++)
                {
                    var response = await _llm.GenerateAsync(request, input.ProviderOverride, ct);
                    result.FinishReason = response.FinishReason;
                    result.ModelsUsed.Add(response.Model);

                    if (response.IsBlocked)
                    {
                        (reply, replyIsSynthetic) = (BlockedReply, true);
                        break;
                    }

                    working.Add(response.Message);

                    if (response.ToolCalls.Count == 0 && !directionsChecked && round < _options.MaxToolRoundsPerTurn - 1
                        && _tools.GetAvailable(context.IsAuthenticated).Any(t => t.Name == "get_directions"))
                    {
                        directionsChecked = true;
                        if (await _repair.MissingDirectionsAsync(context, working[turnStart..], ct) is { } directionsCall)
                        {
                            const string note = "server called get_directions: the model answered distance/travel time without route data";
                            _logger.LogInformation("Repaired tool call: {Note}. Conversation {ConversationId}", note, conversation.Id);
                            working[^1] = new LlmMessage { Role = LlmRole.Assistant, ToolCalls = [directionsCall] };   // drop the made-up answer
                            var toolStopwatch = Stopwatch.StartNew();
                            var directions = await _tools.InvokeAsync(directionsCall, context, ct);
                            result.Collect(directionsCall, directions, toolStopwatch.ElapsedMilliseconds, note);
                            working.Add(LlmMessage.ToolResultFor(directionsCall, directions.ToModelPayload()));
                            continue;
                        }
                    }

                    var toolCalls = response.ToolCalls;
                    if (toolCalls.Count == 0 && round == 0 && context.IsAuthenticated
                        && (ToolCallRepair.UnfinishedReservation(context, working[..turnStart], slotTurn.Slots) ?? ToolCallRepair.StartedReservation(context)) is { } resumed)
                    {
                        _logger.LogInformation("Repaired tool call: server resumed prepare_reservation (the user answered the draft's question). Conversation {ConversationId}", conversation.Id);
                        working[^1] = new LlmMessage { Role = LlmRole.Assistant, ToolCalls = [resumed] };   // drop the repeated question
                        toolCalls = [resumed];
                    }

                    // QA r3 B-PO-05: the model refused a policy question the corpus answers without calling the policy tool
                    if (toolCalls.Count == 0 && round == 0 && round < _options.MaxToolRoundsPerTurn - 1
                        && ToolCallRepair.IsQuestion(input.Message)
                        && _tools.GetAvailable(context.IsAuthenticated).Any(t => t.Name == "get_parking_policies"))
                    {
                        var policyCall = new LlmToolCall("server-policies", "get_parking_policies", new JsonObject());
                        var toolStopwatch = Stopwatch.StartNew();
                        var policies = await _tools.InvokeAsync(policyCall, context, ct);
                        if (policies.Success)   // POLICY_NOT_FOUND: the corpus has no answer, so the model's own reply stands
                        {
                            const string note = "server called get_parking_policies: the model answered a policy question without the policy tool";
                            _logger.LogInformation("Repaired tool call: {Note}. Conversation {ConversationId}", note, conversation.Id);
                            working[^1] = new LlmMessage { Role = LlmRole.Assistant, ToolCalls = [policyCall] };   // drop the ungrounded answer
                            result.Collect(policyCall, policies, toolStopwatch.ElapsedMilliseconds, note);
                            working.Add(LlmMessage.ToolResultFor(policyCall, policies.ToModelPayload()));
                            continue;
                        }
                    }

                    if (toolCalls.Count == 0)
                    {
                        (reply, replyIsSynthetic) = string.IsNullOrWhiteSpace(response.Text)
                            ? (EmptyReply, true)
                            : (response.Text, false);
                        if (replyIsSynthetic) working.RemoveAt(working.Count - 1);   // the empty answer: EmptyReply is written in its place below
                        break;
                    }

                    var roundResults = new List<ToolResult>();
                    foreach (var original in toolCalls)
                    {
                        var toolStopwatch = Stopwatch.StartNew();
                        var repair = await _repair.RepairAsync(original, working, context, ct, slotTurn.Slots, slotTurn.Vehicles);
                        var call = repair.Call;
                        if (repair.Note is not null)
                        {
                            _logger.LogInformation("Repaired tool call: {Note}. Conversation {ConversationId}", repair.Note, conversation.Id);
                            if (!ReferenceEquals(call, original)) ReplaceToolCall(working, original, call);
                        }

                        var toolResult = repair.Reject
                                         ?? ToolGrounding.Check(call, working, repair.GroundedLotIds, repair.PlateVerified, repair.TimesFromSlots)
                                         ?? await _tools.InvokeAsync(call, context, ct);
                        result.Collect(call, toolResult, toolStopwatch.ElapsedMilliseconds, repair.Note);
                        if (!toolResult.Success) lastError = toolResult;
                        working.Add(LlmMessage.ToolResultFor(call, toolResult.ToModelPayload()));
                        roundResults.Add(toolResult);
                        slotTurn = ShadowSlots(slotTurn, call, toolResult, repair.PlateVerified, conversation.Id);
                    }

                    if (ReplyGuard.NotAvailableReply(roundResults) is { } notAvailable) (reply, replyIsSynthetic) = (notAvailable, true);
                    // N-33: a round that only asked the user (which car, which lot) ends the turn; another round let the model
                    // copy a plate from the listed cars and draft for a car the user never chose (live 03/12, 12/12 runs).
                    // BOOKING_ID_UNKNOWN is left out: its next step has the model list the user's bookings in the same turn.
                    else if (roundResults.All(r => r.ErrorCode != ToolCallRepair.BookingIdUnknown)
                             && ReplyGuard.QuestionReply(roundResults) is { } ask) (reply, replyIsSynthetic) = (ask, true);
                    turnResults.AddRange(roundResults);
                }

                if (reply is null) (reply, replyIsSynthetic) = (TooManyStepsReply, true);

                // Live run 02/12: the model reworded the server's question as "Rất tiếc, …" and dropped the slots it repeats back.
                // Only when every tool of the turn only asked: then the model had no Backend data of its own to lose.
                if (!replyIsSynthetic && ReplyGuard.QuestionReply(turnResults) is { } lastQuestion)
                {
                    (reply, replyIsSynthetic) = (lastQuestion, true);
                    working.RemoveAt(working.Count - 1);   // the synthetic-reply write below adds the question: replacing it here doubled it (N-13)
                }

                if (!replyIsSynthetic
                    && ReplyGuard.WithGroundedSpots(reply, ReplyGuard.SpotsIn(working.Skip(turnStart).Select(m => m.ToolResult))) is var grounded
                    && grounded != reply)
                {
                    _logger.LogInformation("Reply claimed spot counts the Backend did not return, rewritten. Conversation {ConversationId}", conversation.Id);
                    (reply, working[^1]) = (grounded, LlmMessage.Assistant(grounded));   // history keeps what the user saw
                }

                if (!replyIsSynthetic
                    && working.Skip(turnStart).LastOrDefault(m => m.ToolName == "get_directions")?.ToolResult?["data"]?["travel_mode"]?.GetValue<string>() is { } mode
                    && ReplyGuard.WithTravelMode(reply, mode) is var withMode && withMode != reply)
                {
                    (reply, working[^1]) = (withMode, LlmMessage.Assistant(withMode));
                }

                if (!replyIsSynthetic && ReplyGuard.WithBrand(reply) is var branded && branded != reply)
                    (reply, working[^1]) = (branded, LlmMessage.Assistant(branded));

                // N-18: on a policy/price turn the model invents fees, minutes or percentages the documents leave to each lot
                if (!replyIsSynthetic && result.PendingActions.Count == 0
                    && working.Skip(turnStart).Any(m => m.ToolName is { } t && NumericGrounding.TopicTools.Contains(t))
                    && NumericGrounding.Ungrounded(reply, working.Where(m => m.IsUserText).Select(m => m.Text!)
                        .Concat(working.Where(m => m.ToolResult is not null).Select(m => m.ToolResult!.ToJsonString(RawJson)))) is { Count: > 0 } invented)
                {
                    _logger.LogWarning("Reply stated figures no tool or user gave ({Figures}), replaced. Conversation {ConversationId}: {Fingerprint}",
                        string.Join(", ", invented), conversation.Id, ReplyGuard.Fingerprint(reply));
                    reply = NumericGrounding.SafeReply(working.Skip(turnStart).Select(m => m.ToolResult));
                    working[^1] = LlmMessage.Assistant(reply);   // history keeps what the user saw, not the invented figures
                    replyIsSynthetic = true;
                }

                var draftOpen = result.PendingActions.Count > 0 || conversation.PendingActions.Values.Any(a => a.ExpiresAt > context.Now);
                if (!replyIsSynthetic && UnsafeReason(reply, context, working, turnStart, conversation, draftOpen, slotTurn.Slots) is { } reason)
                {
                    _logger.LogWarning("Reply replaced ({Reason}). Conversation {ConversationId}: {Fingerprint}",
                        reason, conversation.Id, ReplyGuard.Fingerprint(reply));
                    working.RemoveAt(working.Count - 1);   // the unsafe reply stays out of history – the model must not copy it next turn
                    reply = result.PendingActions.Count > 0 ? ReplyGuard.DraftReply(result.PendingActions.Select(p => p.Summary))
                        : reason == ClaimedReason ? ReplyGuard.NoActionDoneReply
                        : ReplyGuard.SafeReply(lastError?.ErrorCode, lastError?.ErrorMessage);
                    replyIsSynthetic = true;
                }
                // Live run 28/11: after a monthly quote the model said "Mình đã soạn bản nháp… bấm Xác nhận" with no draft open
                else if (!replyIsSynthetic && !draftOpen && ReplyGuard.ClaimsDraft(reply))
                    reply = ReplyGuard.WithoutDraftClaims(reply);
            }
            catch (LlmException ex)
            {
                _logger.LogWarning(ex, "No LLM provider available ({Kind}) → fallback mode. Conversation {ConversationId}",
                    ex.Kind, conversation.Id);

                var (fallbackReply, fallbackActions) = await _fallback.BuildAsync(input.Location, input.Channel, ct, ex.Kind);
                result.Reply = fallbackReply;
                result.Degraded = true;
                result.DegradedReason = ex.Kind.ToString();
                result.Actions.AddRange(fallbackActions.Where(f =>
                    !result.Actions.Any(a => a.Type == f.Type && a.LotId == f.LotId && a.Url == f.Url)));
                result.ElapsedMs = stopwatch.ElapsedMilliseconds;
                return result;   // this turn is not written to history
            }

            if (ReplyGuard.WithoutDoubledLotWord(reply) is var once && once != reply)
            {
                if (!replyIsSynthetic) working[^1] = LlmMessage.Assistant(once);   // history keeps what the user saw
                reply = once;
            }

            // History is sent to the LLM on later turns: the profile answer (name, phone) stays out of it
            if (replyIsSynthetic) working.Add(LlmMessage.Assistant(profileAnswer is not null ? ProfileAnsweredNote : serverAnswer?.HistoryNote ?? reply));
            conversation.ReplaceHistory(working, _options.MaxHistoryMessages);
            CommitSlots(conversation, slotTurn.Slots);
            SupersedeReplacedDrafts(conversation, result.PendingActions, correction, vehicleChangeDraft);
            foreach (var pending in result.PendingActions)
                conversation.AddPendingAction(pending, context.Now);
            conversation.PreviousTurnDrafts = result.PendingActions.Where(p => p.Kind == PendingActionKind.CreateReservation).Select(p => p.Id).ToList();

            result.Reply = reply;
            result.ReplyIsSynthetic = replyIsSynthetic;
            if (!replyIsSynthetic) result.KeepNavigateButtonsNamedIn(reply);
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;

            _logger.LogInformation(
                "Assistant turn: conversation={ConversationId} user={UserId} channel={Channel} models=[{Models}] tools=[{Tools}] finish={Finish} pending={Pending} escalated={Escalated} elapsed={Elapsed}ms",
                conversation.Id, context.UserId ?? "anonymous", input.Channel, string.Join(",", result.ModelsUsed),
                string.Join(",", result.ToolCalls.Select(t => $"{t.Name}:{t.Status}")),
                result.FinishReason, result.PendingActions.Count, result.Escalation is not null, result.ElapsedMs);

            return result;
        }
        finally
        {
            conversation.Gate.Release();
        }
    }

    /// <summary>
    /// A new reservation draft replaces an open one when the user corrected the previous turn's draft (time, car, lot, date), or when it
    /// is the same car at an overlapping time. Two cars booked side by side both stay open.
    /// </summary>
    private static void SupersedeReplacedDrafts(Conversation conversation, IReadOnlyList<PendingAction> shown, bool correction,
        (string DraftId, string SelectedPlate)? vehicleChangeDraft)
    {
        // A typed "xác nhận" shows the open drafts again: only drafts made this turn replace anything
        foreach (var fresh in shown.Where(p => p.Reservation is not null && !conversation.PendingActions.ContainsKey(p.Id)))
        {
            var replaced = conversation.PendingActions.Values.Where(old => old.Reservation is { } r
                && ((correction && conversation.PreviousTurnDrafts.Contains(old.Id))
                    || (vehicleChangeDraft is { } change && old.Id == change.DraftId
                        && PlateNumber.AreEqual(change.SelectedPlate, fresh.Reservation!.PlateNumber) && r.LotId == fresh.Reservation.LotId
                        && r.StartTime == fresh.Reservation.StartTime && r.DurationMinutes == fresh.Reservation.DurationMinutes)
                    || (PlateNumber.AreEqual(r.PlateNumber, fresh.Reservation!.PlateNumber)
                        && r.StartTime < fresh.Reservation.StartTime.AddMinutes(fresh.Reservation.DurationMinutes)
                        && fresh.Reservation.StartTime < r.StartTime.AddMinutes(r.DurationMinutes))));
            foreach (var old in replaced.Select(o => o.Id).ToList()) conversation.Supersede(old);
        }
    }

    private static (string DraftId, string SelectedPlate)? VehicleChangeDraft(Conversation conversation, TaskSlots updated, DateTimeOffset now)
    {
        var previous = conversation.Slots;
        if (previous is not { Flow: TaskFlow.Reservation, Asked: AskedSlot.Vehicle, Plate: { } oldPlate, DraftId: { } id }
            || updated is not { Flow: TaskFlow.Reservation, SideDraft: false, PlateVerified: true, Plate: { Source: SlotSource.User } selected }
            || selected.Turn != updated.Turn || previous.PlateCandidates.Any(p => PlateNumber.AreEqual(p, oldPlate.Value))
            || !previous.PlateCandidates.Any(p => PlateNumber.AreEqual(p, selected.Value))
            || !conversation.PendingActions.TryGetValue(id, out var pending) || pending.ExpiresAt <= now
            || pending.Reservation is not { } old || !PlateNumber.AreEqual(oldPlate.Value, old.PlateNumber)) return null;
        return (id, selected.Value);
    }

    /// <summary>The slots of this turn with the lists they were read against, kept until the turn commits.</summary>
    private sealed record SlotTurn(TaskSlots Slots, IReadOnlyList<ParkingLotInfo>? Lots, IReadOnlyList<VehicleInfo>? Vehicles);

    /// <summary>
    /// Slots after the user's message, on a copy committed only with the history (design 4.2, S2). Shadow mode (step 2): nothing reads
    /// them yet, so a failure is logged and the turn goes on with the committed slots. Guests get no slots (design 8).
    /// </summary>
    private async Task<SlotTurn> NextSlotsAsync(TaskSlots committed, string message, ToolContext context, IReadOnlyList<LlmMessage> history, CancellationToken ct)
    {
        if (context.UserId is not { } userId) return new(committed, null, null);
        try
        {
            // Lots are cached for a few seconds by the Backend client and were just read by the did-you-mean check; vehicles are not cached
            var lots = await _backend.GetParkingLotsAsync(ct);
            var vehicles = SlotUpdater.MayNameVehicle(committed, message) ? await _backend.GetUserVehiclesAsync(userId, ct) : null;
            return new(SlotUpdater.Apply(committed, message, context.Now, lots, vehicles, history, context.Location), lots, vehicles);
        }
        // Shadow mode must not change a turn: even an expired session is left to the calls that answer the user
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Slots not updated this turn. Conversation {ConversationId}", context.ConversationId);
            return new(committed with { Turn = committed.Turn + 1 }, null, null);
        }
    }

    /// <summary>Logs where the repaired call differs from the slots (shadow exit criteria, design 6), then records what the tool did.</summary>
    private SlotTurn ShadowSlots(SlotTurn turn, LlmToolCall call, ToolResult result, bool plateVerified, string conversationId)
    {
        try
        {
            // Exit criterion of S1: a lot or plate the slots hold that grounding still refused because its turn left the history
            if (result.ErrorCode is ToolGrounding.LotNotLookedUp or ToolGrounding.PlateNotVerified)
                _logger.LogInformation("Slots shadow grounding: {Code} while slots hold lot={Lot}({LotSource}) plateVerified={Verified}. Conversation {ConversationId} turn {Turn}",
                    result.ErrorCode, turn.Slots.LotId?.Value, turn.Slots.LotId?.Source, turn.Slots.PlateVerified, conversationId, turn.Slots.Turn);
            if (SlotUpdater.Differences(turn.Slots, call) is { Count: > 0 } diffs)
                _logger.LogInformation("Slots shadow differs: {Differences}. Conversation {ConversationId} turn {Turn}",
                    string.Join("; ", diffs), conversationId, turn.Slots.Turn);
            return turn with { Slots = SlotUpdater.FromToolResult(turn.Slots, call, result, plateVerified, turn.Lots, turn.Vehicles) };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Slots not updated from {Tool}. Conversation {ConversationId}", call.Name, conversationId);
            return turn;
        }
    }

    private void CommitSlots(Conversation conversation, TaskSlots slots)
    {
        conversation.Slots = slots;
        if (slots.Flow != TaskFlow.None || slots.LotId is not null || slots.Plate is not null)
            _logger.LogInformation("Slots: {Slots}. Conversation {ConversationId}", SlotUpdater.Describe(slots), conversation.Id);
    }

    private static AssistantTurnResult Synthetic(Conversation conversation, string reply, Stopwatch stopwatch) =>
        new() { ConversationId = conversation.Id, Reply = reply, ReplyIsSynthetic = true, ElapsedMs = stopwatch.ElapsedMilliseconds };

    /// <summary>The "Ý bạn là …?" question for a misspelt name; a Backend failure skips it rather than failing the turn.</summary>
    private async Task<DidYouMean.Question?> DidYouMeanAsync(string message, CancellationToken ct)
    {
        try { return DidYouMean.Find(message, await _backend.GetParkingLotsAsync(ct)); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            _logger.LogWarning(ex, "Could not load lots for the did-you-mean check");
            return null;
        }
    }

    /// <summary>Questions the server answers from Backend data (spot suggestion, floors, prices of a lot); a Backend failure leaves them to the model.</summary>
    private async Task<ServerAnswer?> ServerAnswerAsync(string message, string? previousReply, ToolContext context, bool inBookingFlow, CancellationToken ct)
    {
        var lotFact = LotFactsQuestion.Requested(message);
        try
        {
            if (lotFact is { } fact) return LotFactsQuestion.Answer(fact, message, previousReply, await _backend.GetParkingLotsAsync(ct));
            if (await SpotSuggestion.AnswerAsync(message, previousReply, context, _backend, _logger, ct) is { } spot) return spot;
            if (FloorQuestion.IsAsked(message, previousReply) && FloorQuestion.Answer(message, await _backend.GetParkingLotsAsync(ct), previousReply) is { } floors)
                return new ServerAnswer(floors);
            if (await PriceQuestion.AnswerAsync(message, previousReply, _backend, context.Now, ct, inBookingFlow) is { } price) return price;
            if (LotComparison.Answer(message, await _backend.GetParkingLotsAsync(ct)) is { } comparison) return new ServerAnswer(comparison);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            if (lotFact is { } fact)
            {
                _logger.LogWarning(ex, "Could not load the requested lot fact from Backend data");
                return new ServerAnswer($"Mình chưa lấy được thông tin {LotFactsQuestion.Topic(fact)} của bãi lúc này.");
            }
            _logger.LogWarning(ex, "Could not answer from Backend data; leaving the question to the model");
        }
        return null;
    }

    /// <summary>Replaces the call in the model's message with the repaired one – history matches the tool result that actually ran.</summary>
    private static void ReplaceToolCall(List<LlmMessage> working, LlmToolCall original, LlmToolCall repaired)
    {
        var index = working.FindLastIndex(m => m.ToolCalls.Contains(original));
        if (index < 0) return;
        var message = working[index];
        working[index] = new LlmMessage
        {
            Role = message.Role,
            Text = message.Text,
            ToolCalls = message.ToolCalls.Select(c => ReferenceEquals(c, original) ? repaired : c).ToList()
        };
    }

    /// <summary>
    /// The user tapped "Confirm"/"Cancel" on a draft shown on screen. The draft is removed before it runs (a double tap cannot create
    /// two reservations); a confirmed one is executed and marks <see cref="Conversation.HasConfirmedAction"/> when it succeeds.
    /// </summary>
    /// <param name="conversationId">The conversation that owns the draft.</param>
    /// <param name="actionId">The id of the draft shown on screen.</param>
    /// <param name="confirm">True to execute the draft, false to drop it without any change.</param>
    /// <param name="ct">The token that cancels the Backend request.</param>
    /// <returns>The outcome status and the user-facing message for the button tap.</returns>
    public async Task<ActionResolution> ResolvePendingActionAsync(string conversationId, string actionId, bool confirm, CancellationToken ct)
    {
        if (!_currentUser.IsAuthenticated)
            return new ActionResolution(ActionResolutionStatus.Unauthorized, "Bạn cần đăng nhập để thực hiện thao tác này.");

        var conversation = _conversations.Find(conversationId, _currentUser.UserId);
        if (conversation is null)
            return new ActionResolution(ActionResolutionStatus.NotFound, "Không tìm thấy hội thoại (có thể đã hết hạn).");

        await conversation.Gate.WaitAsync(ct);
        try
        {
            // Single use: remove before executing so a double tap can't create two reservations.
            if (conversation.SupersededDrafts.Contains(actionId))
                return new ActionResolution(ActionResolutionStatus.Expired, SupersededDraftReply);
            if (!conversation.PendingActions.Remove(actionId, out var action) || action.UserId != _currentUser.UserId)
                return new ActionResolution(ActionResolutionStatus.NotFound, "Bản nháp không tồn tại hoặc đã được xử lý.");

            if (action.ExpiresAt <= VietnamTime.Now)
                return new ActionResolution(ActionResolutionStatus.Expired, "Bản nháp đã hết hạn, vui lòng yêu cầu lại để cập nhật tình trạng chỗ.");

            ActionResolution resolution;
            if (!confirm)
            {
                resolution = new ActionResolution(ActionResolutionStatus.Rejected, "Đã bỏ bản nháp, không có thay đổi nào được thực hiện.");
            }
            else
            {
                var outcome = await _executor.ExecuteAsync(action, ct);
                resolution = new ActionResolution(
                    outcome.Success ? ActionResolutionStatus.Completed : ActionResolutionStatus.Failed,
                    ReplyGuard.WithoutDoubledLotWord(outcome.Message), outcome.ErrorCode, outcome.Actions);
                conversation.HasConfirmedAction |= outcome.Success;
                // Kept for after the user accepts the lot policy: "đặt lại" shows this draft again (Sprint 6 consent)
                var freshExpiry = VietnamTime.Now.AddMinutes(_options.PendingActionTtlMinutes);
                if (outcome.ErrorCode is PendingActionExecutor.PolicyNotAccepted or PendingActionExecutor.ActiveReservationExists
                    && action.Reservation?.StartTime > VietnamTime.Now)
                {
                    var kept = action with { ExpiresAt = freshExpiry };
                    conversation.AddPendingAction(kept, VietnamTime.Now);
                    // An unpaid hold would refuse the kept draft again: it comes back with "đặt lại" once the hold is settled
                    if (outcome.ErrorCode == PendingActionExecutor.PolicyNotAccepted) resolution = resolution with { PendingActions = [kept] };
                }
                if (outcome.Draft is { } followUp)
                {
                    var cancelHold = followUp with { ExpiresAt = freshExpiry };
                    conversation.AddPendingAction(cancelHold, VietnamTime.Now);
                    resolution = resolution with { PendingActions = [cancelHold] };
                }
            }

            conversation.Slots = SlotUpdater.Resolved(conversation.Slots, actionId, confirm, resolution.Status == ActionResolutionStatus.Completed, resolution.ErrorCode);

            // Write to history so the model knows the real outcome on the next chat turn.
            var history = new List<LlmMessage>(conversation.Messages)
            {
                LlmMessage.User($"[Người dùng đã bấm {(confirm ? "XÁC NHẬN" : "HUỶ")} cho bản nháp: {action.Summary}]"),
                LlmMessage.Assistant(resolution.Message)
            };
            conversation.ReplaceHistory(history, _options.MaxHistoryMessages);
            return resolution;
        }
        finally
        {
            conversation.Gate.Release();
        }
    }

    public bool EndConversation(string conversationId) => _conversations.Remove(conversationId, _currentUser.UserId);
}
