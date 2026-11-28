namespace SmartParking.Assistant.Infrastructure.Configuration;

/// <summary>
/// Self-hosted model via the OpenAI API (/v1/chat/completions): Ollama, vLLM, LM Studio, llama.cpp server...
/// </summary>
public sealed class LocalLlmOptions
{
    public const string SectionName = "LocalLlm";

    /// <summary>Ollama: http://localhost:11434/v1/ · vLLM: http://host:8000/v1/</summary>
    public string BaseUrl { get; set; } = "http://localhost:11434/v1/";

    /// <summary>Model name on the server, e.g. "qwen2.5:7b" (Ollama) or the fine-tuned "smartparking-qwen".</summary>
    public string Model { get; set; } = "qwen2.5:7b";

    /// <summary>Not needed for Ollama; vLLM/LM Studio may require it.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>A CPU-only model can be slow (~40 s/turn on a laptop) – use a generous timeout.</summary>
    public int TimeoutSeconds { get; set; } = 90;
    public double Temperature { get; set; } = 0.2;
    public int MaxTokens { get; set; } = 1024;

    /// <summary>
    /// JSON object merged into the request body for server-specific parameters,
    /// vd vLLM + Qwen3: "{\"chat_template_kwargs\":{\"enable_thinking\":false}}".
    /// (Ollama: the context window is set in the Modelfile – see DevTools/llm/Modelfile.)
    /// </summary>
    public string ExtraBodyJson { get; set; } = "";
}

public sealed class SerpApiOptions
{
    public const string SectionName = "SerpApi";

    /// <summary>Set via user-secrets (SerpApi:ApiKey). Empty → the directions tool is hidden from the model.</summary>
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://serpapi.com/";
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Caches directions by (position rounded to ~100m, lot, travel mode) to save quota and latency.</summary>
    public int CacheMinutes { get; set; } = 5;
    public string Language { get; set; } = "vi";
    public string Country { get; set; } = "vn";
}

/// <summary>Which Backend the assistant talks to.</summary>
public sealed class BackendOptions
{
    public const string SectionName = "Backend";

    /// <summary>"Hybrid" (default): real Backend through the API Gateway for what it already serves, mock for the rest.
    /// "Mock": simulated data only (no Backend needed).</summary>
    public string Mode { get; set; } = "Hybrid";

    /// <summary>API Gateway: http://localhost:5169 (dotnet run) · http://localhost:8080 (Docker).</summary>
    public string BaseUrl { get; set; } = "http://localhost:5169/";
    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>Real data only (Khôi 28/11): "Mock" is honoured only when a test sets this; the running service always reads the Backend.</summary>
    public bool AllowMockForTests { get; set; }

    public bool IsMock => AllowMockForTests && Mode.Equals("Mock", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Mock data of MockParkingBackendClient.</summary>
public sealed class MockDataOptions
{
    public const string SectionName = "MockData";

    /// <summary>
    /// null = a different data set on every start (the seed is logged).
    /// Set a fixed number (e.g. 42) to reproduce the exact data set when debugging/testing.
    /// </summary>
    public int? Seed { get; set; }

    /// <summary>Without SerpApi:ApiKey, estimate routes offline (demo/eval) instead of hiding get_directions.</summary>
    public bool EstimateDirections { get; set; }

    /// <summary>Adds ~440 real parking places (Google Maps, 34 areas in 10 cities) with random attributes.</summary>
    public bool IncludeRealPlaces { get; set; } = true;

    /// <summary>Adds lots at the 5 FPT University campuses themselves (Hanoi, HCMC, Da Nang, Can Tho, Quy Nhon).</summary>
    public bool IncludeCampusLots { get; set; } = true;

    /// <summary>Catalogue path (relative to the app's working directory).</summary>
    public string CatalogPath { get; set; } = "Backend/Mock/Data/real-parking-places.json";
}

/// <summary>
/// Azure AI Speech – Text to Speech (REST). Create a "Speech" resource in the Azure portal (free F0 tier: 500,000 characters/month)
/// and take its Key + Region. Set the key via user-secrets "AzureSpeech:Key" or the AzureSpeech__Key environment variable.
/// </summary>
public sealed class AzureSpeechOptions
{
    public const string SectionName = "AzureSpeech";

    public string Key { get; set; } = "";

    /// <summary>Resource region, e.g. "southeastasia" (Singapore – closest to Vietnam).</summary>
    public string Region { get; set; } = "southeastasia";

    /// <summary>vi-VN-HoaiMyNeural (female) · vi-VN-NamMinhNeural (male).</summary>
    public string Voice { get; set; } = "vi-VN-HoaiMyNeural";

    /// <summary>Speaking rate as SSML prosody, e.g. "+0%", "+10%" (faster), "-10%".</summary>
    public string Rate { get; set; } = "+0%";

    /// <summary>Empty → https://{Region}.tts.speech.microsoft.com/cognitiveservices/v1.</summary>
    public string Endpoint { get; set; } = "";

    public Uri EffectiveEndpoint => new(string.IsNullOrWhiteSpace(Endpoint)
        ? $"https://{Region.Trim()}.tts.speech.microsoft.com/cognitiveservices/v1"
        : Endpoint);
}

/// <summary>Self-hosted Piper TTS (piper-tts HTTP server). How to run: services/assistant-service/tts/piper/README.md.</summary>
public sealed class PiperOptions
{
    public const string SectionName = "Piper";

    /// <summary>Empty = off. Piper not running is fine too: a connection error hands over to the next provider at once.</summary>
    public string BaseUrl { get; set; } = "http://localhost:5002/";

    /// <summary>Measured 06/10/2026: vi_VN-vais1000-medium got 5/6 key phrases right; the two "low" voices were unintelligible.</summary>
    public string Voice { get; set; } = "vi_VN-vais1000-medium";

    /// <summary>&gt; 1 speaks slower, &lt; 1 faster; null = the voice's default.</summary>
    public double? LengthScale { get; set; }

    public int TimeoutSeconds { get; set; } = 15;
}
