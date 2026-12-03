namespace SmartParking.Assistant.Api.Contracts;

public class ApiResponse<T>
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public T? Data { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    public static ApiResponse<T> Ok(T data, string message = "Success") => new()
    {
        Success = true,
        Message = message,
        Data = data
    };

    public static ApiResponse<T> Fail(string message, string? errorCode = null) => new()
    {
        Success = false,
        Message = message,
        ErrorCode = errorCode,
        Data = default
    };
}

public static class ErrorCodes
{
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string EmptyMessage = "EMPTY_MESSAGE";
    public const string MessageTooLong = "MESSAGE_TOO_LONG";
    public const string InvalidChannel = "INVALID_CHANNEL";
    public const string InvalidLocation = "INVALID_LOCATION";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string SessionExpired = "SESSION_EXPIRED";
    public const string ActionNotFound = "ACTION_NOT_FOUND";
    public const string ActionExpired = "ACTION_EXPIRED";
    public const string ActionFailed = "ACTION_FAILED";
    public const string RateLimited = "RATE_LIMITED";
    public const string InternalError = "INTERNAL_ERROR";
    public const string SpeechNotFound = "SPEECH_NOT_FOUND";
    public const string TtsUnavailable = "TTS_UNAVAILABLE";
}

/// <param name="Message">User message (or the Speech-to-Text transcript).</param>
/// <param name="ConversationId">Empty on the first turn; later turns send back the value the server returned.</param>
/// <param name="Channel">"text" (default) or "voice" – voice replies are short and markdown-free for TTS.</param>
/// <param name="Location">Device GPS position (optional) for finding nearby lots.</param>
public sealed record ChatRequest(string? Message, string? ConversationId = null, string? Channel = null, LocationDto? Location = null);

public sealed record LocationDto(double Latitude, double Longitude);

public sealed record ResolveActionRequest(bool Confirm);

public sealed class ChatResponseData
{
    public string ConversationId { get; init; } = "";
    public string Reply { get; init; } = "";

    /// <summary>SRS 6.7: the chatbot must disclose that the reply comes from AI. Omitted on confirm/cancel replies (always false there).</summary>
    public bool? IsAiGenerated { get; init; }

    /// <summary>true = LLM unavailable, the reply comes from fallback mode (sorted by distance / FAQ). Omitted on confirm/cancel replies.</summary>
    public bool? Degraded { get; init; }

    public IReadOnlyList<AssistantAction> Actions { get; init; } = [];

    /// <summary>Draft waiting for the user to confirm → call POST .../actions/{id}/confirm. Omitted on confirm/cancel replies.</summary>
    public IReadOnlyList<PendingActionDto>? PendingActions { get; init; }

    public EscalationInfo? Escalation { get; init; }

    /// <summary>
    /// Present when server-side speech is on: GET /api/assistant/speech/{speechId} streams the reply audio
    /// (users don't need a Vietnamese voice installed on their device).
    /// </summary>
    public string? SpeechId { get; init; }

    public DebugInfoDto? Debug { get; init; }

    public static ChatResponseData From(AssistantTurnResult result, bool includeDebug, string? speechId = null) => new()
    {
        SpeechId = speechId,
        ConversationId = result.ConversationId,
        Reply = result.Reply,
        IsAiGenerated = !result.Degraded && !result.ReplyIsSynthetic,   // a server-built reply (tariff, slot) is not model output
        Degraded = result.Degraded,
        Actions = result.Actions,
        PendingActions = result.PendingActions.Select(PendingActionDto.From).ToList(),
        Escalation = result.Escalation,
        Debug = includeDebug ? new DebugInfoDto(result.ToolCalls, result.FinishReason, result.ElapsedMs, result.DegradedReason, result.ModelsUsed) : null
    };

    public static ChatResponseData From(string conversationId, ActionResolution resolution, string? speechId = null) => new()
    {
        SpeechId = speechId,
        ConversationId = conversationId,
        Reply = resolution.Message,
        Actions = resolution.Actions ?? [],
        PendingActions = resolution.PendingActions?.Select(PendingActionDto.From).ToList()
    };
}

public sealed record PendingActionDto(string Id, string Type, string Summary, DateTimeOffset ExpiresAt)
{
    public static PendingActionDto From(PendingAction action) => new(
        action.Id,
        action.Kind switch
        {
            PendingActionKind.CreateReservation => "create_reservation",
            PendingActionKind.CancelReservation => "cancel_reservation",
            PendingActionKind.CreateMonthlyPass => "create_monthly_pass",
            PendingActionKind.RenewMonthlyPass => "renew_monthly_pass",
            PendingActionKind.CancelMonthlyPass => "cancel_monthly_pass",
            _ => action.Kind.ToString()
        },
        action.Summary,
        action.ExpiresAt);
}

public sealed record DebugInfoDto(IReadOnlyList<ToolCallTrace> ToolCalls, string? FinishReason, long ElapsedMs, string? DegradedReason, IReadOnlyList<string> ModelsUsed);
