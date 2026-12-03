using System.Net;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Speech;

/// <summary>
/// Azure AI Speech – Text to Speech over REST. Requests "raw-24khz-16bit-mono-pcm", exactly
/// <see cref="SpeechAudioFormat"/>, so it goes straight to the browser with no transcoding; Azure sends chunked audio
/// so the browser can play as soon as the first chunk arrives.
/// </summary>
public sealed class AzureTtsClient(
    HttpClient http,
    IOptions<AzureSpeechOptions> options,
    ILogger<AzureTtsClient> logger) : ITextToSpeechProvider
{
    public const string OutputFormat = "raw-24khz-16bit-mono-pcm";

    public string Name => "Azure";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.Key) && !string.IsNullOrWhiteSpace(options.Value.Region);

    public async Task<ISpeechStream> OpenAsync(string text, CancellationToken ct)
    {
        if (!IsConfigured) throw new TtsUnavailableException("AzureSpeech:Key or AzureSpeech:Region is missing.");

        var azure = options.Value;
        var request = new HttpRequestMessage(HttpMethod.Post, azure.EffectiveEndpoint)
        {
            Content = new StringContent(Ssml(text, azure.Voice, azure.Rate), Encoding.UTF8, "application/ssml+xml")
        };
        request.Headers.Add("Ocp-Apim-Subscription-Key", azure.Key);
        request.Headers.Add("X-Microsoft-OutputFormat", OutputFormat);
        request.Headers.UserAgent.ParseAdd("SmartParkingAssistant/1.0");

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            request.Dispose();
            throw new TtsUnavailableException($"Azure TTS did not respond ({ex.Message}).", ex);
        }

        if (response.IsSuccessStatusCode)
            return new AzureSpeechStream($"azure:{azure.Voice}", request, response);

        var status = response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);
        logger.LogWarning("Azure TTS HTTP error {Status}: {Body}", (int)status, body.Length > 300 ? body[..300] : body);
        response.Dispose();
        request.Dispose();
        throw new TtsUnavailableException(status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Azure rejected the key (wrong key or region).",
            HttpStatusCode.TooManyRequests => "Azure TTS quota exhausted (free tier: 500,000 characters/month, request/second limit).",
            _ => $"Azure TTS HTTP error {(int)status}."
        });
    }

    /// <summary>Minimal SSML. Text and attributes are escaped – a reply containing "&lt;", "&amp;" can't break the XML.</summary>
    public static string Ssml(string text, string voice, string rate) =>
        "<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"vi-VN\">" +
        $"<voice name=\"{SecurityElement.Escape(voice)}\">" +
        $"<prosody rate=\"{SecurityElement.Escape(rate)}\">{SecurityElement.Escape(text)}</prosody>" +
        "</voice></speak>";
}

public sealed class AzureSpeechStream(string model, HttpRequestMessage request, HttpResponseMessage response) : ISpeechStream
{
    /// <summary>~0.1 s of audio per chunk (24 kHz × 2 bytes).</summary>
    private const int ChunkBytes = 4800;

    public string Model { get; } = model;

    /// <summary>Every chunk has an even byte count (whole 16-bit samples) – an odd byte is held back for the next chunk.</summary>
    public async IAsyncEnumerable<byte[]> ReadChunksAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[ChunkBytes + 1];
        var carry = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(carry, ChunkBytes), ct)) > 0)
        {
            var total = carry + read;
            var even = total & ~1;
            if (even > 0)
                yield return buffer[..even];
            carry = total - even;
            if (carry == 1) buffer[0] = buffer[even];
        }
    }

    public void Dispose()
    {
        response.Dispose();
        request.Dispose();
    }
}
