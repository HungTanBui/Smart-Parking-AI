using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Speech;

/// <summary>
/// Self-hosted Piper TTS (python -m piper.http_server, see services/assistant-service/tts/piper). Free, unlimited,
/// data stays on the server – the safety net when cloud services run out of quota. Piper returns WAV (22,050 Hz with the
/// vi_VN-vais1000-medium voice) → converted to <see cref="SpeechAudioFormat"/>. Piper not running → immediate connection error → next provider.
/// </summary>
public sealed class PiperTtsClient(HttpClient http, IOptions<PiperOptions> options) : ITextToSpeechProvider
{
    public string Name => "Piper";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.BaseUrl);

    public async Task<ISpeechStream> OpenAsync(string text, CancellationToken ct)
    {
        if (!IsConfigured) throw new TtsUnavailableException("Piper:BaseUrl is missing.");

        var piper = options.Value;
        // Piper misreads numbers with "lăm"/"mốt" ("15 phút" → "mười phút") → spell numbers out before sending.
        var body = new JsonObject { ["text"] = VietnameseNumbers.Spell(text) };
        if (!string.IsNullOrWhiteSpace(piper.Voice)) body["voice"] = piper.Voice;
        if (piper.LengthScale is { } lengthScale) body["length_scale"] = lengthScale;

        byte[] wav;
        try
        {
            using var response = await http.PostAsync("synthesize",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            if (!response.IsSuccessStatusCode)
                throw new TtsUnavailableException($"Piper HTTP error {(int)response.StatusCode}.");
            wav = await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new TtsUnavailableException($"Piper is not running or not responding ({ex.Message}).", ex);
        }

        try
        {
            return new BufferedSpeechStream($"piper:{piper.Voice}", WavPcm.ToSpeechFormat(wav));
        }
        catch (InvalidDataException ex)
        {
            throw new TtsUnavailableException($"Piper returned unreadable audio: {ex.Message}", ex);
        }
    }
}

/// <summary>Audio already fully in memory, split into ~0.1 s chunks like the other streams.</summary>
public sealed class BufferedSpeechStream(string model, byte[] pcm) : ISpeechStream
{
    private const int ChunkBytes = 4800;

    public string Model { get; } = model;

    public async IAsyncEnumerable<byte[]> ReadChunksAsync([EnumeratorCancellation] CancellationToken ct)
    {
        for (var offset = 0; offset < pcm.Length; offset += ChunkBytes)
        {
            ct.ThrowIfCancellationRequested();
            yield return pcm[offset..Math.Min(offset + ChunkBytes, pcm.Length)];
            await Task.Yield();
        }
    }

    public void Dispose() { }
}
