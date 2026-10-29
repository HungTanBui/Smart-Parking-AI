using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Speech;

/// <summary>
/// Speaks only sentences THE ASSISTANT PRODUCED: each reply is registered and gets a random speechId.
/// The TTS endpoint never accepts arbitrary text → nobody can use the server as a free TTS service.
/// </summary>
public sealed partial class MemorySpeechStore(IMemoryCache cache, IOptions<TtsOptions> options) : ISpeechStore
{
    private const int MaxCachedAudioBytes = 4 * 1024 * 1024;
    private readonly TtsOptions _options = options.Value;

    public string Register(string text, string? owner = null)
    {
        var id = Guid.NewGuid().ToString("N");
        cache.Set(TextKey(id), (text, owner), TimeSpan.FromMinutes(_options.SpeechTtlMinutes));
        return id;
    }

    public string? GetText(string speechId, string? owner = null) =>
        IdPattern().IsMatch(speechId) && cache.TryGetValue(TextKey(speechId), out (string Text, string? Owner) entry)
                                      && (entry.Owner is null || entry.Owner == owner)
            ? entry.Text
            : null;

    public byte[]? GetAudio(string spokenText) =>
        cache.TryGetValue(AudioKey(spokenText), out byte[]? audio) ? audio : null;

    public void SetAudio(string spokenText, byte[] audio)
    {
        if (audio.Length is 0 or > MaxCachedAudioBytes) return;
        cache.Set(AudioKey(spokenText), audio, TimeSpan.FromMinutes(_options.AudioCacheMinutes));
    }

    private static string TextKey(string id) => $"speech:{id}";

    private string AudioKey(string text) =>
        "tts:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();
}
