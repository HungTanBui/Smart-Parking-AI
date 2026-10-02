using System.Text.Json.Nodes;

namespace SmartParking.Assistant.Application.Llm;

public enum LlmRole { User, Assistant, Tool }

public sealed record LlmToolCall(string Id, string Name, JsonObject Arguments);

/// <summary>
/// Một tin nhắn trong hội thoại, định dạng TRUNG LẬP (không phụ thuộc Gemini/OpenAI/Ollama).
/// Mỗi adapter tự chuyển sang định dạng của nhà cung cấp.
/// </summary>
public sealed class LlmMessage
{
    public required LlmRole Role { get; init; }

    /// <summary>Nội dung chữ (user/assistant).</summary>
    public string? Text { get; init; }

    /// <summary>Các lệnh gọi tool do model sinh ra (role = Assistant).</summary>
    public IReadOnlyList<LlmToolCall> ToolCalls { get; init; } = [];

    /// <summary>Kết quả tool (role = Tool).</summary>
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public JsonObject? ToolResult { get; init; }

    /// <summary>
    /// Dữ liệu riêng của nhà cung cấp cần gửi lại nguyên văn ở lượt sau (vd. content Gemini có thoughtSignature).
    /// Adapter khác bỏ qua.
    /// </summary>
    public string? Provider { get; init; }
    public JsonObject? ProviderState { get; init; }

    public bool IsUserText => Role == LlmRole.User && !string.IsNullOrEmpty(Text);

    public static LlmMessage User(string text) => new() { Role = LlmRole.User, Text = text };
    public static LlmMessage Assistant(string text) => new() { Role = LlmRole.Assistant, Text = text };

    public static LlmMessage ToolResultFor(LlmToolCall call, JsonObject payload) => new()
    {
        Role = LlmRole.Tool,
        ToolCallId = call.Id,
        ToolName = call.Name,
        ToolResult = payload
    };
}

public sealed record LlmToolDeclaration(string Name, string Description, JsonObject? Parameters);

/// <param name="SystemPrompt">Phần cố định (giữ nguyên giữa các request để model tự host dùng lại KV cache).</param>
/// <param name="TurnContext">Phần thay đổi theo lượt (giờ, đăng nhập, GPS) – adapter tự đặt ở vị trí phù hợp.</param>
public sealed record LlmRequest(string SystemPrompt, IReadOnlyList<LlmMessage> Messages, IReadOnlyList<LlmToolDeclaration> Tools, string? TurnContext = null);

public sealed class LlmResponse
{
    /// <summary>Tin nhắn assistant để lưu vào history (gồm text và/hoặc tool calls).</summary>
    public required LlmMessage Message { get; init; }
    public string? FinishReason { get; init; }
    public bool IsBlocked { get; init; }

    /// <summary>Định danh "provider:model" đã thực sự trả lời.</summary>
    public required string Model { get; init; }

    public string Text => Message.Text ?? "";
    public IReadOnlyList<LlmToolCall> ToolCalls => Message.ToolCalls;
}

public enum LlmErrorKind { NotConfigured, RateLimited, Timeout, Unavailable, BadRequest, ModelUnavailable, InvalidResponse }

public sealed class LlmException(LlmErrorKind kind, string message, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public LlmErrorKind Kind { get; } = kind;
    public int? StatusCode { get; } = statusCode;
}
