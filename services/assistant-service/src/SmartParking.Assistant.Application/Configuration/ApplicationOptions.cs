namespace SmartParking.Assistant.Application.Configuration;

/// <summary>LLM provider selection.</summary>
public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    /// <summary>
    /// ILlmClient priority order by name. Only "Local" exists today (self-hosted model via the OpenAI API – Ollama/vLLM):
    /// conversation data never leaves the server. Empty → ["Local"]. No usable LLM → rule-based fallback mode.
    /// </summary>
    public List<string> Providers { get; set; } = [];

    public IReadOnlyList<string> EffectiveProviders =>
        Providers.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() is { Count: > 0 } configured ? configured : ["Local"];
}

public sealed class GoogleMapsOptions
{
    public const string SectionName = "GoogleMaps";

    /// <summary>
    /// Google Maps Embed API key (optional). This key IS sent to the browser (iframe), so restrict it
    /// by HTTP referrer in Google Cloud Console. Empty → keyless embed (dev/demo).
    /// </summary>
    public string EmbedApiKey { get; set; } = "";
}

public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    public int MaxToolRoundsPerTurn { get; set; } = 5;
    public int MaxHistoryMessages { get; set; } = 30;
    public int MaxMessageLength { get; set; } = 2000;
    public int ConversationTtlMinutes { get; set; } = 30;
    public int PendingActionTtlMinutes { get; set; } = 15;
    public double DefaultSearchRadiusKm { get; set; } = 5;
    public double MaxSearchRadiusKm { get; set; } = 20;

    /// <summary>Include the tool trace in responses. Development only.</summary>
    public bool IncludeDebugInfo { get; set; }

    /// <summary>
    /// On startup, send the fixed prompt part (system + tools) of the text and voice channels to the self-hosted model so it sits
    /// in the KV cache. On CPU the first ~3,200 tokens take minutes; once warm, the user's first reply takes only ~30 seconds.
    /// Needs Ollama with ≥ 2 slots (OLLAMA_NUM_PARALLEL=2) to keep both channels cached.
    /// </summary>
    public bool WarmUpOnStartup { get; set; }

    /// <summary>
    /// Enables the tools/parameters model v6 learned: get_my_account (monthly passes, debt, receipts), sort_by/open_now/filters in lot search.
    /// Off keeps the prompt exactly as v3 was trained on – an untrained model tends to misuse unfamiliar tools.
    /// </summary>
    public bool ExtendedTools { get; set; }

    public string SupportContact { get; set; } = "";
}

/// <summary>
/// Server-side speech – users don't need a Vietnamese voice installed. Providers are picked by <see cref="Providers"/>;
/// provider settings live in the "AzureSpeech" and "Piper" sections.
/// </summary>
public sealed class TtsOptions
{
    public const string SectionName = "Tts";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Provider priority; providers without a key are skipped, a failing one hands over to the next.
    /// Empty → <see cref="DefaultProviders"/>.
    /// </summary>
    public List<string> Providers { get; set; } = [];

    /// <summary>
    /// Azure first: Vietnamese neural voice, PCM 24 kHz out of the box, free tier 500,000 characters/month (needs a key).
    /// Piper next: self-hosted, free, unlimited – a less natural voice but never runs out of quota.
    /// </summary>
    public static IReadOnlyList<string> DefaultProviders { get; } = ["Azure", "Piper"];

    public IReadOnlyList<string> EffectiveProviders =>
        Providers.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() is { Count: > 0 } configured ? configured : DefaultProviders;

    /// <summary>Max length of one read-out (cut at a sentence end) to control cost.</summary>
    public int MaxChars { get; set; } = 600;

    /// <summary>Max duration of a whole audio stream.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>How long a speechId stays valid after the reply.</summary>
    public int SpeechTtlMinutes { get; set; } = 10;

    /// <summary>Cache generated audio (repeated sentences cost no quota).</summary>
    public int AudioCacheMinutes { get; set; } = 60;

}
