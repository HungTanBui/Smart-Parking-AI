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
    public const string ConversationNotFound = "CONVERSATION_NOT_FOUND";
    public const string ActionNotFound = "ACTION_NOT_FOUND";
    public const string ActionExpired = "ACTION_EXPIRED";
    public const string ActionFailed = "ACTION_FAILED";
    public const string RateLimited = "RATE_LIMITED";
    public const string InternalError = "INTERNAL_ERROR";
    public const string SpeechNotFound = "SPEECH_NOT_FOUND";
    public const string TtsUnavailable = "TTS_UNAVAILABLE";
}

/// <param name="Message">Tin nhắn người dùng (hoặc transcript từ Speech-to-Text).</param>
/// <param name="ConversationId">Bỏ trống ở lượt đầu; các lượt sau gửi lại giá trị server trả về.</param>
/// <param name="Channel">"text" (mặc định) hoặc "voice" – voice trả lời ngắn, không markdown để đọc TTS.</param>
/// <param name="Location">Vị trí GPS của thiết bị (tuỳ chọn) để tìm bãi gần.</param>
public sealed record ChatRequest(string? Message, string? ConversationId = null, string? Channel = null, LocationDto? Location = null);

public sealed record LocationDto(double Latitude, double Longitude);

public sealed record ResolveActionRequest(bool Confirm);

public sealed class ChatResponseData
{
    public string ConversationId { get; init; } = "";
    public string Reply { get; init; } = "";

    /// <summary>SRS 6.7: chatbot phải cho biết đây là câu trả lời của AI.</summary>
    public bool IsAiGenerated { get; init; }

    /// <summary>true = LLM không khả dụng, câu trả lời từ chế độ dự phòng (xếp theo khoảng cách / FAQ).</summary>
    public bool Degraded { get; init; }

    public IReadOnlyList<AssistantAction> Actions { get; init; } = [];

    /// <summary>Bản nháp chờ người dùng bấm xác nhận → gọi POST .../actions/{id}/confirm.</summary>
    public IReadOnlyList<PendingActionDto> PendingActions { get; init; } = [];

    public EscalationInfo? Escalation { get; init; }

    /// <summary>
    /// Có khi server bật giọng đọc: GET /api/assistant/speech/{speechId} để stream âm thanh câu trả lời
    /// (người dùng không cần cài giọng tiếng Việt trên máy).
    /// </summary>
    public string? SpeechId { get; init; }

    public DebugInfoDto? Debug { get; init; }

    public static ChatResponseData From(AssistantTurnResult result, bool includeDebug, string? speechId = null) => new()
    {
        SpeechId = speechId,
        ConversationId = result.ConversationId,
        Reply = result.Reply,
        IsAiGenerated = !result.Degraded,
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
        IsAiGenerated = false,
        Actions = resolution.Actions ?? []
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
            _ => action.Kind.ToString()
        },
        action.Summary,
        action.ExpiresAt);
}

public sealed record DebugInfoDto(IReadOnlyList<ToolCallTrace> ToolCalls, string? FinishReason, long ElapsedMs, string? DegradedReason, IReadOnlyList<string> ModelsUsed);
