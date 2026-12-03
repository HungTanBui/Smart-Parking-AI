using System.Text.Json.Nodes;

namespace SmartParking.Assistant.Application.Llm;

public enum LlmRole { User, Assistant, Tool }

public sealed record LlmToolCall(string Id, string Name, JsonObject Arguments);

/// <summary>
/// A conversation message in a PROVIDER-NEUTRAL format.
/// Each adapter converts it to its provider's format.
/// </summary>
public sealed class LlmMessage
{
    public required LlmRole Role { get; init; }

    /// <summary>Text content (user/assistant).</summary>
    public string? Text { get; init; }

    /// <summary>Tool calls produced by the model (role = Assistant).</summary>
    public IReadOnlyList<LlmToolCall> ToolCalls { get; init; } = [];

    /// <summary>Tool result (role = Tool).</summary>
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public JsonObject? ToolResult { get; init; }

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

/// <param name="SystemPrompt">The fixed part (unchanged across requests so the self-hosted model reuses the KV cache).</param>
/// <param name="TurnContext">The per-turn part (time, sign-in, GPS) – the adapter places it where it fits.</param>
public sealed record LlmRequest(string SystemPrompt, IReadOnlyList<LlmMessage> Messages, IReadOnlyList<LlmToolDeclaration> Tools, string? TurnContext = null);

public sealed class LlmResponse
{
    /// <summary>Assistant message to store in history (text and/or tool calls).</summary>
    public required LlmMessage Message { get; init; }
    public string? FinishReason { get; init; }
    public bool IsBlocked { get; init; }

    /// <summary>"provider:model" id that actually answered.</summary>
    public required string Model { get; init; }

    public string Text => Message.Text ?? "";
    public IReadOnlyList<LlmToolCall> ToolCalls => Message.ToolCalls;
}

public enum LlmErrorKind { NotConfigured, RateLimited, Timeout, Unavailable, BadRequest, ModelUnavailable, InvalidResponse, Starting }

public sealed class LlmException(LlmErrorKind kind, string message, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public LlmErrorKind Kind { get; } = kind;
    public int? StatusCode { get; } = statusCode;
}
