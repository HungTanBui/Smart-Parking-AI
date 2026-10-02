using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Vòng điều phối 1 lượt hội thoại:
///   user message → LLM (kèm tool) → [tool calls → Backend → kết quả tool → LLM]* → câu trả lời.
/// LLM là Gemini hoặc model tự host (Ollama/vLLM) tuỳ Llm:Providers – orchestrator không phụ thuộc nhà cung cấp.
/// Hỗ trợ nhiều lượt (history), nhiều tool/lượt, gọi tool song song; ghi dữ liệu chỉ qua bản nháp + xác nhận.
/// </summary>
public sealed class AssistantOrchestrator
{
    private const string BlockedReply = "Xin lỗi, mình không thể hỗ trợ yêu cầu này. Bạn cần giúp gì về bãi đỗ xe không?";
    private const string EmptyReply = "Xin lỗi, mình chưa tạo được câu trả lời. Bạn có thể hỏi lại ngắn gọn hơn không?";
    private const string TooManyStepsReply = "Yêu cầu này hơi phức tạp, bạn có thể tách thành từng câu hỏi nhỏ hơn giúp mình không?";

    private readonly LlmRouter _llm;
    private readonly ToolRegistry _tools;
    private readonly IConversationStore _conversations;
    private readonly PendingActionExecutor _executor;
    private readonly FallbackResponder _fallback;
    private readonly ICurrentUser _currentUser;
    private readonly AssistantOptions _options;
    private readonly ILogger<AssistantOrchestrator> _logger;

    public AssistantOrchestrator(
        LlmRouter llm,
        ToolRegistry tools,
        IConversationStore conversations,
        PendingActionExecutor executor,
        FallbackResponder fallback,
        ICurrentUser currentUser,
        IOptions<AssistantOptions> options,
        ILogger<AssistantOrchestrator> logger)
    {
        _llm = llm;
        _tools = tools;
        _conversations = conversations;
        _executor = executor;
        _fallback = fallback;
        _currentUser = currentUser;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<AssistantTurnResult> ChatAsync(ChatTurnInput input, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var conversation = _conversations.GetOrCreate(input.ConversationId, _currentUser.UserId);
        await conversation.Gate.WaitAsync(ct);
        try
        {
            var context = new ToolContext
            {
                ConversationId = conversation.Id,
                UserId = _currentUser.UserId,
                Location = input.Location,
                Channel = input.Channel,
                Now = VietnamTime.Now,
                PendingActionTtl = TimeSpan.FromMinutes(_options.PendingActionTtlMinutes)
            };

            var result = new AssistantTurnResult { ConversationId = conversation.Id };
            var working = new List<LlmMessage>(conversation.Messages) { LlmMessage.User(input.Message) };
            var request = new LlmRequest(
                SystemPromptBuilder.BuildStatic(context),
                working,
                _tools.GetAvailable(context.IsAuthenticated)
                    .Select(t => new LlmToolDeclaration(t.Name, t.Description, t.Parameters))
                    .ToList(),
                SystemPromptBuilder.BuildContext(context));

            string? reply = null;
            var replyIsSynthetic = false;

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

                    if (response.ToolCalls.Count == 0)
                    {
                        (reply, replyIsSynthetic) = string.IsNullOrWhiteSpace(response.Text)
                            ? (EmptyReply, true)
                            : (response.Text, false);
                        break;
                    }

                    foreach (var call in response.ToolCalls)
                    {
                        var toolStopwatch = Stopwatch.StartNew();
                        var toolResult = await _tools.InvokeAsync(call, context, ct);
                        result.Collect(call, toolResult, toolStopwatch.ElapsedMilliseconds);
                        working.Add(LlmMessage.ToolResultFor(call, toolResult.ToModelPayload()));
                    }
                }

                if (reply is null) (reply, replyIsSynthetic) = (TooManyStepsReply, true);
            }
            catch (LlmException ex)
            {
                _logger.LogWarning(ex, "Không LLM provider nào khả dụng ({Kind}) → chuyển chế độ dự phòng. Conversation {ConversationId}",
                    ex.Kind, conversation.Id);

                var (fallbackReply, fallbackActions) = await _fallback.BuildAsync(input.Location, input.Channel, ct);
                result.Reply = fallbackReply;
                result.Degraded = true;
                result.DegradedReason = ex.Kind.ToString();
                result.Actions.AddRange(fallbackActions);
                result.ElapsedMs = stopwatch.ElapsedMilliseconds;
                return result;   // không ghi lượt này vào history
            }

            if (replyIsSynthetic) working.Add(LlmMessage.Assistant(reply));
            conversation.ReplaceHistory(working, _options.MaxHistoryMessages);
            foreach (var pending in result.PendingActions)
                conversation.AddPendingAction(pending, context.Now);

            result.Reply = reply;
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

    /// <summary>Người dùng bấm "Xác nhận"/"Huỷ" cho một bản nháp trên màn hình.</summary>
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
            // Dùng một lần: xoá trước khi thực thi để bấm 2 lần không tạo 2 đặt chỗ.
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
                    outcome.Message, outcome.ErrorCode, outcome.Actions);
            }

            // Ghi vào history để lượt chat sau model biết kết quả thật.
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
