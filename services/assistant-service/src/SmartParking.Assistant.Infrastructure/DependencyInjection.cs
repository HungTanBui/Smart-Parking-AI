using SmartParking.Assistant.Infrastructure.Backend.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Implements the Application ports. Swapping a provider (e.g. mock Backend → gRPC) only changes this file.</summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<LocalLlmOptions>(config.GetSection(LocalLlmOptions.SectionName));
        services.Configure<SerpApiOptions>(config.GetSection(SerpApiOptions.SectionName));
        services.Configure<MockDataOptions>(config.GetSection(MockDataOptions.SectionName));
        services.Configure<BackendOptions>(config.GetSection(BackendOptions.SectionName));
        services.AddMemoryCache();

        // ── LLM: OpenAI API (self-hosted Ollama / vLLM / LM Studio) – conversation data never leaves the server ──
        services.AddHttpClient<OpenAiCompatibleLlmClient>((sp, http) =>
        {
            var local = sp.GetRequiredService<IOptions<LocalLlmOptions>>().Value;
            http.BaseAddress = BaseUri(local.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(local.TimeoutSeconds);
        });
        services.AddTransient<ILlmClient>(sp => sp.GetRequiredService<OpenAiCompatibleLlmClient>());
        services.AddTransient<ILlmHealthCheck>(sp => sp.GetRequiredService<OpenAiCompatibleLlmClient>());

        // ── Real-time directions (SerpApi). SerpApi takes api_key in the query string →
        //    RemoveAllLoggers so HttpClient never logs the URL (which holds the key). ──
        services.AddHttpClient<SerpApiDirectionsClient>((sp, http) =>
        {
            var serp = sp.GetRequiredService<IOptions<SerpApiOptions>>().Value;
            http.BaseAddress = BaseUri(serp.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(serp.TimeoutSeconds);
        }).RemoveAllLoggers();
        // No SerpApi key: Hybrid → the Backend's ETA API; Mock (demo/eval) → offline estimate with MockData:EstimateDirections,
        // otherwise get_directions stays hidden.
        services.AddTransient<IDirectionsService>(sp =>
        {
            var serp = sp.GetRequiredService<SerpApiDirectionsClient>();
            if (serp.IsConfigured) return serp;
            if (!sp.GetRequiredService<IOptions<BackendOptions>>().Value.IsMock) return ActivatorUtilities.CreateInstance<BackendDirectionsClient>(sp);
            return sp.GetRequiredService<IOptions<MockDataOptions>>().Value.EstimateDirections
                ? new EstimatedDirectionsClient()
                : serp;
        });

        // ── Server-side speech: Azure AI Speech + self-hosted Piper.
        //    The order is decided by TtsRouter (Application) from Tts:Providers. ──
        services.Configure<AzureSpeechOptions>(config.GetSection(AzureSpeechOptions.SectionName));
        services.Configure<PiperOptions>(config.GetSection(PiperOptions.SectionName));
        services.AddSingleton<ISpeechStore, MemorySpeechStore>();
        services.AddHttpClient<AzureTtsClient>((sp, http) =>
            http.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<TtsOptions>>().Value.TimeoutSeconds));
        services.AddTransient<ITextToSpeechProvider>(sp => sp.GetRequiredService<AzureTtsClient>());
        services.AddHttpClient<PiperTtsClient>((sp, http) =>
        {
            var piper = sp.GetRequiredService<IOptions<PiperOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(piper.BaseUrl)) http.BaseAddress = BaseUri(piper.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(piper.TimeoutSeconds);
        });
        services.AddTransient<ITextToSpeechProvider>(sp => sp.GetRequiredService<PiperTtsClient>());

        // ── Conversations: in memory (single instance). Several instances → swap in Redis. ──
        services.AddSingleton<IConversationStore, MemoryConversationStore>();

        // ── Backend: Backend:Mode = Hybrid (real API Gateway where the Backend has the API, mock for the rest) | Mock. ──
        services.AddSingleton<MockParkingBackendClient>();
        services.AddHttpClient(HybridParkingBackendClient.HttpClientName, (sp, http) =>
        {
            var backend = sp.GetRequiredService<IOptions<BackendOptions>>().Value;
            http.BaseAddress = BaseUri(backend.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(backend.TimeoutSeconds);
        });
        services.AddSingleton<IParkingBackendClient>(sp => sp.GetRequiredService<IOptions<BackendOptions>>().Value.IsMock
            ? sp.GetRequiredService<MockParkingBackendClient>()
            : ActivatorUtilities.CreateInstance<HybridParkingBackendClient>(sp));
        return services;
    }

    private static Uri BaseUri(string url) => new(url.EndsWith('/') ? url : url + "/");
}
