using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.DTOs;

/// <param name="ProviderOverride">Chỉ ở Development: ép dùng 1 LLM provider để so sánh (header X-Dev-Llm-Provider).</param>
public sealed record ChatTurnInput(string Message, string? ConversationId, AssistantChannel Channel, GeoPoint? Location, string? ProviderOverride = null);

public sealed record ToolCallTrace(string Name, JsonObject? Arguments, string Status, string? ErrorCode, long DurationMs);

public sealed class AssistantTurnResult
{
    public required string ConversationId { get; init; }
    public string Reply { get; set; } = "";
    public bool Degraded { get; set; }
    /// <summary>Lý do chuyển chế độ dự phòng (NotConfigured, RateLimited, Timeout...) – chỉ trả ra ở debug.</summary>
    public string? DegradedReason { get; set; }
    public List<AssistantAction> Actions { get; } = [];
    public List<PendingAction> PendingActions { get; } = [];
    public EscalationInfo? Escalation { get; set; }
    public List<ToolCallTrace> ToolCalls { get; } = [];
    public string? FinishReason { get; set; }
    /// <summary>Các model đã thực sự trả lời trong lượt này (theo thứ tự gọi).</summary>
    public List<string> ModelsUsed { get; } = [];
    public long ElapsedMs { get; set; }

    internal void Collect(LlmToolCall call, ToolResult result, long durationMs)
    {
        ToolCalls.Add(new ToolCallTrace(call.Name, call.Arguments.DeepClone().AsObject(), result.Status, result.ErrorCode, durationMs));
        foreach (var action in result.Actions)
        {
            if (!Actions.Any(a => a.Type == action.Type && a.LotId == action.LotId && a.Url == action.Url))
                Actions.Add(action);
        }
        if (result.PendingAction is not null) PendingActions.Add(result.PendingAction);
        if (result.Escalation is not null) Escalation = result.Escalation;
    }
}

public enum ActionResolutionStatus { Completed, Rejected, Failed, NotFound, Expired, Unauthorized }

public sealed record ActionResolution(ActionResolutionStatus Status, string Message, string? ErrorCode = null, IReadOnlyList<AssistantAction>? Actions = null);
