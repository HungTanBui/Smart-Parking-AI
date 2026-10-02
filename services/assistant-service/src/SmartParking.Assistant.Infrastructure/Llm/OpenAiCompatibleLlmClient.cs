using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Llm;

/// <summary>
/// LLM tự host qua API chuẩn OpenAI (POST {BaseUrl}chat/completions) có function calling:
/// Ollama, vLLM, LM Studio, llama.cpp server, TGI... Dữ liệu hội thoại không rời khỏi hạ tầng của mình.
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly LocalLlmOptions _options;
    private readonly JsonObject? _extraBody;

    public OpenAiCompatibleLlmClient(HttpClient http, IOptions<LocalLlmOptions> options, ILogger<OpenAiCompatibleLlmClient> logger)
    {
        _http = http;
        _options = options.Value;
        if (!string.IsNullOrWhiteSpace(_options.ExtraBodyJson))
        {
            try { _extraBody = JsonNode.Parse(_options.ExtraBodyJson) as JsonObject; }
            catch (JsonException ex) { logger.LogWarning(ex, "LocalLlm:ExtraBodyJson không phải JSON hợp lệ – bỏ qua."); }
        }
    }

    public string Name => "Local";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.BaseUrl) && !string.IsNullOrWhiteSpace(_options.Model);

    public async Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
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
            throw new LlmException(LlmErrorKind.Timeout, $"Model tự host không phản hồi trong {_options.TimeoutSeconds}s.", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Unavailable, $"Không kết nối được LLM tự host tại {_options.BaseUrl} (server đã chạy chưa?).", inner: ex);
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
                    HttpStatusCode.NotFound => LlmErrorKind.ModelUnavailable,     // Ollama: model chưa pull
                    HttpStatusCode.BadRequest => LlmErrorKind.BadRequest,
                    HttpStatusCode.TooManyRequests => LlmErrorKind.RateLimited,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LlmErrorKind.NotConfigured,
                    _ => LlmErrorKind.Unavailable
                }, $"LLM tự host trả lỗi HTTP {status}: {detail}", status);
            }
            return Parse(body);
        }
    }

    private JsonObject BuildPayload(LlmRequest request)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt } };

        // Bối cảnh thay đổi (giờ, GPS...) đặt NGAY TRONG câu hỏi mới nhất, không tách thành system message:
        // Ollama gộp mọi system message lên đầu prompt → phần đầu đổi mỗi phút → mất KV cache.
        // Đặt ở cuối thì phần đầu (system + tool + lịch sử) giữ nguyên, server chỉ phải xử lý phần đuôi mới.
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
                                ["arguments"] = c.Arguments.ToJsonString()   // chuẩn OpenAI: arguments là CHUỖI JSON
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

    // ── Định dạng dùng chung với bộ sinh dữ liệu fine-tune (DevTools/llm/finetune): train và chạy thật phải GIỐNG HỆT ──

    /// <summary>Câu hỏi mới nhất kèm bối cảnh lượt (giờ, đăng nhập, GPS).</summary>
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
            // Chuẩn OpenAI cho phép properties rỗng; tool không tham số vẫn phải có object schema.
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
            root = JsonNode.Parse(body) as JsonObject ?? throw new LlmException(LlmErrorKind.InvalidResponse, "Response không phải JSON object.");
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, "Không parse được response của LLM tự host.", inner: ex);
        }

        if ((root["choices"] as JsonArray)?.FirstOrDefault() is not JsonObject choice || choice["message"] is not JsonObject message)
            throw new LlmException(LlmErrorKind.InvalidResponse, "Response không có choices[0].message.");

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

    /// <summary>Chuẩn OpenAI trả arguments dạng chuỗi JSON; một số server trả thẳng object.</summary>
    private static JsonObject ParseArguments(JsonNode? node)
    {
        if (node is JsonObject obj) return (JsonObject)obj.DeepClone();
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            try { return JsonNode.Parse(s) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { return new JsonObject(); }   // model sinh JSON hỏng → tool nhận tham số rỗng và báo thiếu
        }
        return new JsonObject();
    }

    /// <summary>Model có chế độ suy nghĩ (Qwen3, DeepSeek-R1...) có thể trả kèm &lt;think&gt;...&lt;/think&gt; – không đưa cho người dùng.</summary>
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
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping   // giữ tiếng Việt, đỡ tốn token
    };
}
