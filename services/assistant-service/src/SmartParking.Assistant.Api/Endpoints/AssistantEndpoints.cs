using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Api.Endpoints;

public static class AssistantEndpoints
{
    public const string RateLimitPolicy = "assistant";
    public const string SpeechRateLimitPolicy = "assistant-speech";

    public static IEndpointRouteBuilder MapAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/assistant")
            .WithTags("AI Assistant")
            .RequireRateLimiting(RateLimitPolicy);

        group.MapPost("/chat", ChatAsync)
            .WithName("AssistantChat")
            .WithSummary("Send a message (text or voice transcript) to the AI assistant")
            .Produces<ApiResponse<ChatResponseData>>()
            .Produces<ApiResponse<ChatResponseData>>(StatusCodes.Status400BadRequest);

        group.MapPost("/conversations/{conversationId}/actions/{actionId}/confirm", ResolveActionAsync)
            .WithName("ResolvePendingAction")
            .WithSummary("User taps Confirm (confirm=true) or Cancel (confirm=false) on a reservation/cancellation draft")
            .Produces<ApiResponse<ChatResponseData>>()
            .Produces<ApiResponse<ChatResponseData>>(StatusCodes.Status400BadRequest)
            .Produces<ApiResponse<ChatResponseData>>(StatusCodes.Status401Unauthorized)
            .Produces<ApiResponse<ChatResponseData>>(StatusCodes.Status404NotFound);

        group.MapDelete("/conversations/{conversationId}", EndConversation)
            .WithName("EndConversation")
            .WithSummary("End and delete the conversation")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        // Its own limit: it only plays a speechId issued by /chat to the same caller, but each miss can cost a TTS call.
        group.MapGet("/speech/{speechId}", StreamSpeechAsync)
            .WithName("AssistantSpeech")
            .WithSummary("Stream the spoken reply (16-bit PCM, 24 kHz, mono) – use the speechId from the /chat response")
            .RequireRateLimiting(SpeechRateLimitPolicy)
            .Produces(StatusCodes.Status200OK, contentType: SpeechAudioFormat.ContentType)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound)
            .Produces<ApiResponse<object>>(StatusCodes.Status500InternalServerError);

        return app;
    }

    private static async Task StreamSpeechAsync(
        string speechId,
        HttpContext http,
        ISpeechStore store,
        ITextToSpeech tts,
        IOptions<TtsOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var text = store.GetText(speechId, Caller(http));
        if (text is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            await http.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("speechId không tồn tại hoặc đã hết hạn.", ErrorCodes.SpeechNotFound), ct);
            return;
        }

        var spoken = SpeechText.Prepare(text, options.Value.MaxChars);
        http.Response.Headers["X-Audio-Sample-Rate"] = SpeechAudioFormat.SampleRate.ToString();
        http.Response.Headers.CacheControl = "no-store";

        if (store.GetAudio(spoken) is { } cached)
        {
            http.Response.ContentType = SpeechAudioFormat.ContentType;
            http.Response.Headers["X-Tts-Model"] = "cache";
            await http.Response.Body.WriteAsync(cached, ct);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));

        ISpeechStream stream;
        try
        {
            stream = await tts.OpenAsync(spoken, timeout.Token);
        }
        catch (TtsUnavailableException ex)
        {
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await http.Response.WriteAsJsonAsync(ApiResponse<object>.Fail(ex.Message, ErrorCodes.TtsUnavailable), ct);
            return;
        }

        using (stream)
        {
            http.Response.ContentType = SpeechAudioFormat.ContentType;
            http.Response.Headers["X-Tts-Model"] = stream.Model;
            http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

            using var all = new MemoryStream();
            try
            {
                await foreach (var chunk in stream.ReadChunksAsync(timeout.Token))
                {
                    await http.Response.Body.WriteAsync(chunk, timeout.Token);
                    await http.Response.Body.FlushAsync(timeout.Token);
                    all.Write(chunk);
                }
                store.SetAudio(spoken, all.ToArray());
            }
            catch (OperationCanceledException)
            {
                // The user interrupted (client cancelled the request) or it timed out: stop streaming, don't cache a partial clip.
            }
            catch (Exception ex)
            {
                // Headers already sent → the status code can't change; just log and end the stream.
                loggerFactory.CreateLogger("AssistantSpeech").LogWarning(ex, "TTS stream interrupted (model {Model})", stream.Model);
            }
        }
    }

    private static string? RegisterSpeech(ISpeechStore store, ITextToSpeech tts, string reply, HttpContext http) =>
        // No caller address → no owner to bind the clip to, and an unowned clip could be played by anyone who learns its id
        tts.IsConfigured && !string.IsNullOrWhiteSpace(reply) && Caller(http) is { } caller ? store.Register(reply, caller) : null;

    // The audio element sends no token, so the speechId is bound to the client IP (forwarded by the Gateway)
    private static string? Caller(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static async Task<IResult> ChatAsync(
        ChatRequest request,
        AssistantOrchestrator orchestrator,
        IOptions<AssistantOptions> options,
        ISpeechStore speech,
        ITextToSpeech tts,
        HttpContext http,
        IHostEnvironment environment,
        CancellationToken ct)
    {
        // Development only: force one provider (e.g. "Local") to compare quality – see llm/eval (services/assistant-service/llm).
        var providerOverride = environment.IsDevelopment() && http.Request.Headers.TryGetValue("X-Dev-Llm-Provider", out var forced)
            ? forced.ToString().Trim() is { Length: > 0 } name ? name : null
            : null;

        var message = request.Message?.Trim();
        if (string.IsNullOrEmpty(message))
            return BadRequest("Nội dung tin nhắn không được để trống.", ErrorCodes.EmptyMessage);
        if (message.Length > options.Value.MaxMessageLength)
            return BadRequest($"Tin nhắn tối đa {options.Value.MaxMessageLength} ký tự.", ErrorCodes.MessageTooLong);

        AssistantChannel channel;
        switch (request.Channel?.Trim().ToLowerInvariant())
        {
            case null or "" or "text": channel = AssistantChannel.Text; break;
            case "voice": channel = AssistantChannel.Voice; break;
            default: return BadRequest("channel chỉ nhận 'text' hoặc 'voice'.", ErrorCodes.InvalidChannel);
        }

        GeoPoint? location = null;
        if (request.Location is { } loc)
        {
            if (loc.Latitude is < -90 or > 90 || loc.Longitude is < -180 or > 180
                || double.IsNaN(loc.Latitude) || double.IsNaN(loc.Longitude))
                return BadRequest("Toạ độ không hợp lệ.", ErrorCodes.InvalidLocation);
            location = new GeoPoint(loc.Latitude, loc.Longitude);
        }

        var result = await orchestrator.ChatAsync(new ChatTurnInput(message, request.ConversationId, channel, location, providerOverride), ct);
        return Results.Ok(ApiResponse<ChatResponseData>.Ok(
            ChatResponseData.From(result, options.Value.IncludeDebugInfo, RegisterSpeech(speech, tts, result.Reply, http)),
            result.Degraded ? "Trợ lý AI tạm gián đoạn, đang dùng chế độ dự phòng." : "Xử lý thành công."));
    }

    private static async Task<IResult> ResolveActionAsync(
        string conversationId,
        string actionId,
        ResolveActionRequest request,
        AssistantOrchestrator orchestrator,
        ISpeechStore speech,
        ITextToSpeech tts,
        HttpContext http,
        CancellationToken ct)
    {
        var resolution = await orchestrator.ResolvePendingActionAsync(conversationId, actionId, request.Confirm, ct);
        var data = ChatResponseData.From(conversationId, resolution, RegisterSpeech(speech, tts, resolution.Message, http));

        return resolution.Status switch
        {
            ActionResolutionStatus.Completed or ActionResolutionStatus.Rejected =>
                Results.Ok(ApiResponse<ChatResponseData>.Ok(data, resolution.Message)),
            ActionResolutionStatus.Unauthorized => Fail(resolution.Message, ErrorCodes.Unauthorized, StatusCodes.Status401Unauthorized),
            ActionResolutionStatus.NotFound => Fail(resolution.Message, ErrorCodes.ActionNotFound, StatusCodes.Status404NotFound),
            ActionResolutionStatus.Expired => Fail(resolution.Message, ErrorCodes.ActionExpired, StatusCodes.Status400BadRequest),
            // A failure the user can act on (POLICY_NOT_ACCEPTED: open the lot page, then confirm the kept draft) carries its buttons in data
            _ when resolution.Actions is { Count: > 0 } || resolution.PendingActions is { Count: > 0 } => Results.Json(
                new ApiResponse<ChatResponseData> { Success = false, Message = resolution.Message, ErrorCode = resolution.ErrorCode ?? ErrorCodes.ActionFailed, Data = data },
                statusCode: StatusCodes.Status400BadRequest),
            _ => Fail(resolution.Message, resolution.ErrorCode ?? ErrorCodes.ActionFailed, StatusCodes.Status400BadRequest)
        };
    }

    private static IResult EndConversation(string conversationId, AssistantOrchestrator orchestrator) =>
        orchestrator.EndConversation(conversationId) ? Results.NoContent() : Results.NotFound();

    private static IResult BadRequest(string message, string code) =>
        Results.BadRequest(ApiResponse<ChatResponseData>.Fail(message, code));

    private static IResult Fail(string message, string code, int statusCode) =>
        Results.Json(ApiResponse<ChatResponseData>.Fail(message, code), statusCode: statusCode);
}
