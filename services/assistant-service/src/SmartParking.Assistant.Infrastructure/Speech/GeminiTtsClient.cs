using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Speech;

/// <summary>
/// Gemini TTS dạng stream (streamGenerateContent?alt=sse). Mỗi sự kiện SSE chứa một đoạn PCM
/// 16-bit little-endian, 24 kHz, mono ("audio/l16; rate=24000; channels=1") → chuyển thẳng xuống trình duyệt.
/// </summary>
public sealed class GeminiTtsClient(
    HttpClient http,
    IOptions<GeminiOptions> gemini,
    IOptions<TtsOptions> tts,
    ILogger<GeminiTtsClient> logger) : ITextToSpeech
{
    public bool IsConfigured => tts.Value.Enabled && !string.IsNullOrWhiteSpace(gemini.Value.ApiKey);

    /// <summary>
    /// Mở luồng âm thanh. Chỉ chuyển sang model dự phòng khi model trước lỗi NGAY từ đầu (chưa phát byte nào),
    /// để người nghe không bao giờ nghe 2 giọng lẫn nhau.
    /// </summary>
    public async Task<ISpeechStream> OpenAsync(string text, CancellationToken ct)
    {
        if (!IsConfigured) throw new TtsUnavailableException("TTS chưa được bật hoặc thiếu Gemini:ApiKey.");

        var payload = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = text })
            }),
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("AUDIO"),
                ["speechConfig"] = new JsonObject
                {
                    ["voiceConfig"] = new JsonObject
                    {
                        ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = tts.Value.Voice }
                    }
                }
            }
        }.ToJsonString();

        foreach (var model in tts.Value.EffectiveModels)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"models/{model}:streamGenerateContent?alt=sse")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("x-goog-api-key", gemini.Value.ApiKey);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning("TTS model {Model} không phản hồi ({Error}) → thử model kế", model, ex.Message);
                request.Dispose();
                continue;
            }

            if (response.IsSuccessStatusCode)
                return new TtsStream(model, request, response);

            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogWarning("TTS model {Model} lỗi HTTP {Status}: {Body}", model, (int)response.StatusCode, body.Length > 300 ? body[..300] : body);
            var status = response.StatusCode;
            response.Dispose();
            request.Dispose();
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new TtsUnavailableException("Gemini từ chối key khi tạo giọng đọc.");
        }

        throw new TtsUnavailableException("Không model TTS nào khả dụng.");
    }
}

public sealed class TtsStream(string model, HttpRequestMessage request, HttpResponseMessage response) : ISpeechStream
{
    public string Model { get; } = model;

    public async IAsyncEnumerable<byte[]> ReadChunksAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var parts = JsonNode.Parse(line[5..])?["candidates"]?[0]?["content"]?["parts"] as JsonArray;
            foreach (var part in parts ?? [])
            {
                if (part?["inlineData"]?["data"] is JsonValue data && data.TryGetValue<string>(out var base64) && base64.Length > 0)
                    yield return Convert.FromBase64String(base64);
            }
        }
    }

    public void Dispose()
    {
        response.Dispose();
        request.Dispose();
    }
}
