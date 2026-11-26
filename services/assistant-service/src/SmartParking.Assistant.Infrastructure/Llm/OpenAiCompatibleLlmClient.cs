using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Llm;

/// <summary>
/// Self-hosted LLM via the OpenAI API (POST {BaseUrl}chat/completions) with function calling:
/// Ollama, vLLM, LM Studio, llama.cpp server, TGI... The conversation (messages and tool results) goes to whatever
/// LocalLlm:BaseUrl points at, which may be a third-party cloud endpoint – keep personal data out of prompts.
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient, ILlmHealthCheck
{
    private readonly HttpClient _http;
    private readonly LocalLlmOptions _options;
    private readonly JsonObject? _extraBody;
    private readonly ILogger<OpenAiCompatibleLlmClient> _logger;

    public OpenAiCompatibleLlmClient(HttpClient http, IOptions<LocalLlmOptions> options, ILogger<OpenAiCompatibleLlmClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        if (!string.IsNullOrWhiteSpace(_options.ExtraBodyJson))
        {
            try { _extraBody = JsonNode.Parse(_options.ExtraBodyJson) as JsonObject; }
            catch (JsonException ex) { logger.LogWarning(ex, "LocalLlm:ExtraBodyJson is not valid JSON – ignored."); }
        }
    }

    public string Name => "Local";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.BaseUrl) && !string.IsNullOrWhiteSpace(_options.Model);

    /// <summary>GET {BaseUrl}models (OpenAI standard – Ollama/vLLM both have it): is the server up, is the model loaded. At most 5 seconds.</summary>
    /// <param name="ct">The caller's cancellation token; caller cancellation is propagated.</param>
    /// <returns>The model's health state, with timeouts and connection or JSON failures reported as offline.</returns>
    public async Task<LlmHealth> CheckAsync(CancellationToken ct)
    {
        if (!IsConfigured) return new LlmHealth(_options.Model, "not_configured");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await _http.GetAsync("models", timeout.Token);
            if (!response.IsSuccessStatusCode) return new LlmHealth(_options.Model, "error");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token));
            var loaded = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                && data.EnumerateArray().Any(m => m.TryGetProperty("id", out var id) && id.GetString() is { } name
                    && (name == _options.Model || name.StartsWith(_options.Model + ":", StringComparison.Ordinal)));
            return new LlmHealth(_options.Model, loaded ? "ready" : "model_missing");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                   || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new LlmHealth(_options.Model, "offline");
        }
    }

    public async Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
    {
        try
        {
            return await SendAsync(request, ct);
        }
        // The model repeats tokens until Ollama cuts it off → resampling once usually works (v6 1000-case eval: 5 reservations fell back).
        catch (LlmException ex) when (ex.StatusCode == 500 && ex.Message.Contains("repeat limit", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Self-hosted LLM hit the token repeat limit – retrying once.");
            return await SendAsync(request, ct);
        }
    }

    private async Task<LlmResponse> SendAsync(LlmRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(BuildPayload(request).ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            message.Headers.Authorization = new("Bearer", _options.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(message, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, $"The self-hosted model did not respond within {_options.TimeoutSeconds}s.", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Unavailable, $"Could not reach the self-hosted LLM at {_options.BaseUrl} (is the server running?).", inner: ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var detail = ExtractError(body);
                throw new LlmException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => LlmErrorKind.ModelUnavailable,     // Ollama: model not pulled
                    HttpStatusCode.BadRequest => LlmErrorKind.BadRequest,
                    HttpStatusCode.TooManyRequests => LlmErrorKind.RateLimited,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LlmErrorKind.NotConfigured,
                    _ => LlmErrorKind.Unavailable
                }, $"Self-hosted LLM returned HTTP {status}: {detail}", status);
            }
            return Parse(body);
        }
    }

    private JsonObject BuildPayload(LlmRequest request)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt } };

        // The changing context (time, GPS...) goes INSIDE the latest question, not as a separate system message:
        // Ollama merges every system message to the top of the prompt → the prefix changes every minute → the KV cache is lost.
        // At the end, the prefix (system + tools + history) stays the same and the server only processes the new tail.
        var contextIndex = request.TurnContext is null ? -1 : LastIndexOfUserText(request.Messages);
        for (var i = 0; i < request.Messages.Count; i++)
        {
            var m = request.Messages[i];
            switch (m.Role)
            {
                case LlmRole.User:
                    var content = i == contextIndex ? FormatUserTurn(request.TurnContext, m.Text ?? "") : m.Text ?? "";
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                    break;

                case LlmRole.Assistant:
                    var assistant = new JsonObject { ["role"] = "assistant", ["content"] = m.Text ?? "" };
                    if (m.ToolCalls.Count > 0)
                    {
                        assistant["tool_calls"] = new JsonArray(m.ToolCalls.Select(c => (JsonNode)new JsonObject
                        {
                            ["id"] = c.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = c.Name,
                                ["arguments"] = c.Arguments.ToJsonString()   // OpenAI standard: arguments is a JSON STRING
                            }
                        }).ToArray());
                    }
                    messages.Add(assistant);
                    break;

                case LlmRole.Tool:
                    messages.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = m.ToolCallId,
                        ["name"] = m.ToolName,
                        ["content"] = SerializeToolResult(m.ToolResult)
                    });
                    break;
            }
        }

        var payload = new JsonObject
        {
            ["model"] = _options.Model,
            ["messages"] = messages,
            ["temperature"] = _options.Temperature,
            ["max_tokens"] = _options.MaxTokens,
            ["stream"] = false
        };

        if (request.Tools.Count > 0)
        {
            payload["tools"] = new JsonArray(request.Tools.Select(t => (JsonNode)ToOpenAiTool(t)).ToArray());
            payload["tool_choice"] = "auto";
        }

        if (_extraBody is not null)
        {
            foreach (var (key, value) in _extraBody)
                payload[key] = value?.DeepClone();
        }

        return payload;
    }

    // ── Format shared with the fine-tune data generator (DevTools/llm/finetune): training and production must be IDENTICAL ──

    /// <summary>The latest question with the turn context (time, sign-in, GPS).</summary>
    public static string FormatUserTurn(string? turnContext, string text) =>
        turnContext is null ? text : $"{turnContext}\n\n# Tin nhắn của người dùng\n{text}";

    public static string SerializeToolResult(JsonObject? result) =>
        result?.ToJsonString(ToolJsonWriteOptions) ?? "{}";

    public static JsonObject ToOpenAiTool(LlmToolDeclaration tool) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = tool.Name,
            ["description"] = tool.Description,
            // The OpenAI standard allows empty properties; a tool without parameters still needs an object schema.
            ["parameters"] = tool.Parameters?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
        }
    };

    private static int LastIndexOfUserText(IReadOnlyList<LlmMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
            if (messages[i].IsUserText) return i;
        return -1;
    }

    private LlmResponse Parse(string body)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(body) as JsonObject ?? throw new LlmException(LlmErrorKind.InvalidResponse, "The response is not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, "Could not parse the self-hosted LLM response.", inner: ex);
        }

        // The cloud Worker (deploy/llm-cloud) answers "the model is starting" as a fake completion while the GPU boots; it is not
        // a model reply, so it must not be shown or kept in history as one
        if (root["id"]?.GetValue<string>() is { } completionId && completionId.StartsWith("chatcmpl-wake-", StringComparison.Ordinal))
            throw new LlmException(LlmErrorKind.Starting, "The cloud model is still starting.");

        if ((root["choices"] as JsonArray)?.FirstOrDefault() is not JsonObject choice || choice["message"] is not JsonObject message)
            throw new LlmException(LlmErrorKind.InvalidResponse, "The response has no choices[0].message.");

        var calls = new List<LlmToolCall>();
        var index = 0;
        foreach (var call in (message["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var function = call["function"] as JsonObject;
            var name = function?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;

            calls.Add(new LlmToolCall(
                call["id"]?.GetValue<string>() is { Length: > 0 } id ? id : $"call_{index}",
                name,
                ParseArguments(function!["arguments"])));
            index++;
        }

        var text = StripThinking(message["content"]?.GetValue<string>());
        return new LlmResponse
        {
            Message = new LlmMessage { Role = LlmRole.Assistant, Text = text, ToolCalls = calls },
            FinishReason = choice["finish_reason"]?.GetValue<string>(),
            IsBlocked = choice["finish_reason"]?.GetValue<string>() == "content_filter",
            Model = $"local:{root["model"]?.GetValue<string>() ?? _options.Model}"
        };
    }

    /// <summary>The OpenAI standard returns arguments as a JSON string; some servers return the object directly.</summary>
    private static JsonObject ParseArguments(JsonNode? node)
    {
        if (node is JsonObject obj) return (JsonObject)obj.DeepClone();
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            try { return JsonNode.Parse(s) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { return new JsonObject(); }   // broken JSON from the model → the tool gets empty arguments and reports what's missing
        }
        return new JsonObject();
    }

    /// <summary>Thinking models (Qwen3, DeepSeek-R1...) may include &lt;think&gt;...&lt;/think&gt; – never shown to the user.</summary>
    private static string? StripThinking(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var end = text.IndexOf("</think>", StringComparison.Ordinal);
        return (end >= 0 ? text[(end + "</think>".Length)..] : text).Trim();
    }

    private static string ExtractError(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            return node?["error"]?["message"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>() ?? Truncate(body);
        }
        catch
        {
            return Truncate(body);
        }

        static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
    }

    private static readonly JsonSerializerOptions ToolJsonWriteOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping   // keep Vietnamese as is, fewer tokens
    };
}
