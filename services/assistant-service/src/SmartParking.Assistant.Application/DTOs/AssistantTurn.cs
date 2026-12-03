using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.DTOs;

/// <param name="ProviderOverride">Development only: force one LLM provider for comparison (header X-Dev-Llm-Provider).</param>
public sealed record ChatTurnInput(string Message, string? ConversationId, AssistantChannel Channel, GeoPoint? Location, string? ProviderOverride = null);

/// <param name="Repair">The server repaired the model's call before running it (e.g. "lot_id 81 → 5") – null if unchanged.</param>
public sealed record ToolCallTrace(string Name, JsonObject? Arguments, string Status, string? ErrorCode, long DurationMs, string? Repair = null);

public sealed class AssistantTurnResult
{
    public required string ConversationId { get; init; }
    public string Reply { get; set; } = "";
    public bool Degraded { get; set; }
    /// <summary>The reply was written by the server (Backend data or a fixed sentence), not by the model.</summary>
    public bool ReplyIsSynthetic { get; set; }
    /// <summary>Why fallback mode kicked in (NotConfigured, RateLimited, Timeout...) – returned only in debug.</summary>
    public string? DegradedReason { get; set; }
    public List<AssistantAction> Actions { get; } = [];
    public List<PendingAction> PendingActions { get; } = [];
    public EscalationInfo? Escalation { get; set; }
    public List<ToolCallTrace> ToolCalls { get; } = [];
    public string? FinishReason { get; set; }
    /// <summary>Models that actually answered in this turn (in call order).</summary>
    public List<string> ModelsUsed { get; } = [];
    public long ElapsedMs { get; set; }

    internal void Collect(LlmToolCall call, ToolResult result, long durationMs, string? repair = null)
    {
        ToolCalls.Add(new ToolCallTrace(call.Name, call.Arguments.DeepClone().AsObject(), result.Status, result.ErrorCode, durationMs, repair));
        foreach (var action in result.Actions)
        {
            if (!Actions.Any(a => a.Type == action.Type && a.LotId == action.LotId && a.Url == action.Url))
                Actions.Add(action);
        }
        if (result.PendingAction is not null) PendingActions.Add(result.PendingAction);
        if (result.Escalation is not null) Escalation = result.Escalation;
    }

    /// <summary>
    /// The model often lists fewer lots than the tool returned: keep only the "navigate" buttons of lots the reply names,
    /// so buttons match the text. A reply that names none (e.g. a short voice reply) keeps them all.
    /// </summary>
    internal void KeepNavigateButtonsNamedIn(string reply)
    {
        var text = TextSearch.Fold(reply);
        bool Unnamed(AssistantAction a) => a.Type == "navigate" &&
            !TextSearch.ContainsTerm(text, TextSearch.Fold(a.Label[AssistantAction.NavigateLabelPrefix.Length..]));
        if (Actions.Any(a => a.Type == "navigate" && !Unnamed(a))) Actions.RemoveAll(Unnamed);
    }
}

public enum ActionResolutionStatus { Completed, Rejected, Failed, NotFound, Expired, Unauthorized }

public sealed record ActionResolution(ActionResolutionStatus Status, string Message, string? ErrorCode = null, IReadOnlyList<AssistantAction>? Actions = null,
    IReadOnlyList<PendingAction>? PendingActions = null);
