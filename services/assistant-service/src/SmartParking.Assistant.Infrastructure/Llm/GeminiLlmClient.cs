using System.Net;
using System.Text.Json.Nodes;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Llm;

/// <summary>
/// Adapter Gemini REST API (generateContent): chuyển history trung lập ↔ "contents" của Gemini,
/// chuyển model dự phòng khi lỗi tạm thời. Không chứa logic nghiệp vụ.
/// </summary>
public sealed class GeminiLlmClient : ILlmClient
{
    private const string ProviderKey = "gemini";

    /// <summary>
    /// Gemini 3 yêu cầu thoughtSignature cho functionCall trong lượt hiện tại. Với lệnh gọi do provider KHÁC sinh ra
    /// (vd. đổi từ Local sang Gemini giữa lượt) không có chữ ký thật → dùng giá trị bỏ qua kiểm tra mà Google tài liệu hoá.
    /// </summary>
    private const string SkipSignature = "skip_thought_signature_validator";

    private static readonly HashSet<HttpStatusCode> TransientStatusCodes =
    [
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    ];

    private readonly HttpClient _http;
    private readonly GeminiOptions _options;
    private readonly ILogger<GeminiLlmClient> _logger;

    public GeminiLlmClient(HttpClient http, IOptions<GeminiOptions> options, ILogger<GeminiLlmClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public string Name => "Gemini";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.ApiKey);

    public async Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new LlmException(LlmErrorKind.NotConfigured, "Gemini:ApiKey chưa được cấu hình.");

        var models = _options.EffectiveModels;
        LlmException? lastError = null;
        for (var i = 0; i < models.Count; i++)
        {
            try
            {
                return await GenerateWithModelAsync(models[i], request, ct);
            }
            // Lỗi key (401/403) thì model nào cũng vậy → dừng luôn. Còn lại (503/429/404/400/timeout) thử model kế.
            catch (LlmException ex) when (ex.Kind != LlmErrorKind.NotConfigured && i < models.Count - 1)
            {
                _logger.LogWarning("Gemini model {Model} lỗi ({Kind}): {Message} → chuyển sang {Next}",
                    models[i].Name, ex.Kind, ex.Message, models[i + 1].Name);
                lastError = ex;
            }
        }

        throw lastError ?? new LlmException(LlmErrorKind.NotConfigured, "Chưa cấu hình model Gemini nào.");
    }

    private async Task<LlmResponse> GenerateWithModelAsync(GeminiModelOptions model, LlmRequest request, CancellationToken ct)
    {
        var payload = BuildPayload(request, model).ToJsonString();
        var path = $"models/{model.Name}:generateContent";

        for (var attempt = 0; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            // Key đi qua header, không nằm trong URL (tránh lộ key trong log/proxy).
            message.Headers.Add("x-goog-api-key", _options.ApiKey);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(message, ct);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                if (await ShouldRetryAsync(attempt, "timeout", ct)) continue;
                throw new LlmException(LlmErrorKind.Timeout, "Gemini không phản hồi kịp thời.", inner: ex);
            }
            catch (HttpRequestException ex)
            {
                if (await ShouldRetryAsync(attempt, ex.Message, ct)) continue;
                throw new LlmException(LlmErrorKind.Unavailable, "Không kết nối được tới Gemini.", inner: ex);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                if (response.IsSuccessStatusCode)
                    return Parse(body, model.Name);

                var status = (int)response.StatusCode;
                if (TransientStatusCodes.Contains(response.StatusCode) && await ShouldRetryAsync(attempt, $"HTTP {status}", ct))
                    continue;

                throw new LlmException(Classify(response.StatusCode),
                    $"Gemini trả lỗi HTTP {status}: {ExtractErrorMessage(body)}", status);
            }
        }
    }

    // ── history trung lập → contents của Gemini ────────────────────

    private JsonObject BuildPayload(LlmRequest request, GeminiModelOptions model)
    {
        var generationConfig = new JsonObject
        {
            ["temperature"] = _options.Temperature,
            ["maxOutputTokens"] = _options.MaxOutputTokens
        };
        if (!string.IsNullOrWhiteSpace(model.ThinkingLevel))
            generationConfig["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = model.ThinkingLevel };
        else if (model.ThinkingBudget is { } budget)
            generationConfig["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = budget };

        var payload = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject
                {
                    ["text"] = request.TurnContext is null ? request.SystemPrompt : request.SystemPrompt + "\n\n" + request.TurnContext
                })
            },
            ["contents"] = ToContents(request.Messages),
            ["generationConfig"] = generationConfig
        };

        if (request.Tools.Count > 0)
        {
            var declarations = new JsonArray();
            foreach (var tool in request.Tools)
            {
                var declaration = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description };
                // Gemini từ chối object schema có "properties" rỗng → tool không tham số thì bỏ hẳn "parameters".
                if (tool.Parameters is not null)
                    declaration["parameters"] = tool.Parameters.DeepClone();
                declarations.Add(declaration);
            }

            payload["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
            payload["toolConfig"] = new JsonObject
            {
                ["functionCallingConfig"] = new JsonObject { ["mode"] = "AUTO" }
            };
        }

        return payload;
    }

    private static JsonArray ToContents(IReadOnlyList<LlmMessage> messages)
    {
        var contents = new JsonArray();
        var geminiCallIds = new HashSet<string>();   // id do chính Gemini cấp → được phép gửi lại trong functionResponse
        JsonArray? pendingToolParts = null;

        void FlushToolParts()
        {
            if (pendingToolParts is null) return;
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = pendingToolParts });
            pendingToolParts = null;
        }

        foreach (var m in messages)
        {
            if (m.Role != LlmRole.Tool) FlushToolParts();

            switch (m.Role)
            {
                case LlmRole.User:
                    contents.Add(TextContent("user", m.Text ?? ""));
                    break;

                case LlmRole.Assistant when m.Provider == ProviderKey && m.ProviderState is not null:
                    // Gửi lại nguyên văn (giữ thoughtSignature).
                    contents.Add(m.ProviderState.DeepClone());
                    foreach (var part in (m.ProviderState["parts"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (part["functionCall"]?["id"]?.GetValue<string>() is { } id) geminiCallIds.Add(id);
                    }
                    break;

                case LlmRole.Assistant:
                    var parts = new JsonArray();
                    if (!string.IsNullOrEmpty(m.Text)) parts.Add(new JsonObject { ["text"] = m.Text });
                    foreach (var call in m.ToolCalls)
                    {
                        parts.Add(new JsonObject
                        {
                            ["functionCall"] = new JsonObject { ["name"] = call.Name, ["args"] = call.Arguments.DeepClone() },
                            ["thoughtSignature"] = SkipSignature
                        });
                    }
                    if (parts.Count > 0) contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
                    break;

                case LlmRole.Tool:
                    var response = new JsonObject
                    {
                        ["name"] = m.ToolName,
                        ["response"] = m.ToolResult?.DeepClone() ?? new JsonObject()
                    };
                    if (m.ToolCallId is not null && geminiCallIds.Contains(m.ToolCallId)) response["id"] = m.ToolCallId;
                    (pendingToolParts ??= []).Add(new JsonObject { ["functionResponse"] = response });
                    break;
            }
        }

        FlushToolParts();
        return contents;
    }

    private static JsonObject TextContent(string role, string text) => new()
    {
        ["role"] = role,
        ["parts"] = new JsonArray(new JsonObject { ["text"] = text })
    };

    // ── response Gemini → tin nhắn trung lập ───────────────────────

    private static LlmResponse Parse(string json, string model)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject
                   ?? throw new LlmException(LlmErrorKind.InvalidResponse, "Response Gemini không phải JSON object.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new LlmException(LlmErrorKind.InvalidResponse, "Không parse được response Gemini.", inner: ex);
        }

        var modelId = $"{ProviderKey}:{model}";
        var blockReason = root["promptFeedback"]?["blockReason"]?.GetValue<string>();
        if ((root["candidates"] as JsonArray)?.FirstOrDefault() is not JsonObject candidate)
            return new LlmResponse
            {
                Message = LlmMessage.Assistant(""),
                FinishReason = blockReason ?? "NO_CANDIDATE",
                IsBlocked = true,
                Model = modelId
            };

        var finishReason = candidate["finishReason"]?.GetValue<string>();
        var content = candidate["content"] as JsonObject;
        var calls = new List<LlmToolCall>();
        var text = new StringBuilder();

        foreach (var part in (content?["parts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (part["functionCall"] is JsonObject call)
            {
                calls.Add(new LlmToolCall(
                    call["id"]?.GetValue<string>() ?? $"g_{Guid.NewGuid():N}"[..10],
                    call["name"]?.GetValue<string>() ?? "",
                    call["args"]?.DeepClone() as JsonObject ?? new JsonObject()));
            }
            else if (part["text"] is JsonValue value && part["thought"]?.GetValue<bool>() != true)
            {
                text.Append(value.GetValue<string>());
            }
        }

        if (content is not null)
        {
            candidate.Remove("content");   // tách khỏi cây gốc để lưu vào history
            content["role"] ??= "model";
        }

        return new LlmResponse
        {
            Message = new LlmMessage
            {
                Role = LlmRole.Assistant,
                Text = text.ToString().Trim(),
                ToolCalls = calls,
                Provider = ProviderKey,
                ProviderState = content
            },
            FinishReason = blockReason ?? finishReason,
            IsBlocked = blockReason is not null || finishReason is "SAFETY" or "PROHIBITED_CONTENT" or "BLOCKLIST" or "SPII",
            Model = modelId
        };
    }

    private async Task<bool> ShouldRetryAsync(int attempt, string reason, CancellationToken ct)
    {
        if (attempt >= _options.MaxRetriesPerModel) return false;
        var delay = TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt));
        _logger.LogWarning("Gemini lỗi tạm thời ({Reason}), thử lại lần {Attempt} sau {Delay}ms", reason, attempt + 1, delay.TotalMilliseconds);
        await Task.Delay(delay, ct);
        return true;
    }

    private static LlmErrorKind Classify(HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests => LlmErrorKind.RateLimited,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LlmErrorKind.NotConfigured,
        HttpStatusCode.BadRequest => LlmErrorKind.BadRequest,
        HttpStatusCode.NotFound => LlmErrorKind.ModelUnavailable,
        _ => LlmErrorKind.Unavailable
    };

    private static string ExtractErrorMessage(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>() ?? Truncate(body);
        }
        catch
        {
            return Truncate(body);
        }

        static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
    }
}
