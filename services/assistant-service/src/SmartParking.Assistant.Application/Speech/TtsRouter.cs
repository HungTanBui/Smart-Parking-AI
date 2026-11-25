using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Speech;

/// <summary>
/// Picks the voice provider in Tts:Providers order (e.g. ["Azure", "Piper"]): if the first provider fails RIGHT AWAY (bad key,
/// free tier exhausted, overload) the next takes over – listeners never hear two voices in one sentence.
/// No usable provider → the frontend reads aloud with the browser's voice (no speechId).
/// </summary>
public sealed class TtsRouter(IEnumerable<ITextToSpeechProvider> providers, IOptions<TtsOptions> options, ILogger<TtsRouter> logger)
    : ITextToSpeech
{
    private readonly Dictionary<string, ITextToSpeechProvider> _providers =
        providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured => options.Value.Enabled && Candidates().Count > 0;

    public async Task<ISpeechStream> OpenAsync(string text, CancellationToken ct)
    {
        if (!options.Value.Enabled) throw new TtsUnavailableException("Server-side speech is off (Tts:Enabled = false).");

        var candidates = Candidates();
        if (candidates.Count == 0)
            throw new TtsUnavailableException(
                $"No speech provider configured in the chain [{string.Join(", ", options.Value.EffectiveProviders)}].");

        TtsUnavailableException? lastError = null;
        foreach (var provider in candidates)
        {
            try
            {
                return await provider.OpenAsync(text, ct);
            }
            catch (TtsUnavailableException ex)
            {
                logger.LogWarning("TTS provider {Provider} unavailable: {Message}", provider.Name, ex.Message);
                lastError = ex;
            }
        }

        throw new TtsUnavailableException("No speech provider is available.", lastError);
    }

    private List<ITextToSpeechProvider> Candidates() =>
        options.Value.EffectiveProviders
            .Select(name => _providers.GetValueOrDefault(name))
            .OfType<ITextToSpeechProvider>()
            .Where(p => p.IsConfigured)
            .ToList();
}
