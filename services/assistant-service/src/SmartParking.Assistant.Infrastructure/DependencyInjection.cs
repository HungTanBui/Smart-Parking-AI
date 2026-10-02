using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Cài đặt các cổng của Application. Đổi nhà cung cấp (vd Backend mock → gRPC) chỉ sửa ở đây.</summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<GeminiOptions>(config.GetSection(GeminiOptions.SectionName));
        services.Configure<LocalLlmOptions>(config.GetSection(LocalLlmOptions.SectionName));
        services.Configure<SerpApiOptions>(config.GetSection(SerpApiOptions.SectionName));
        services.Configure<MockDataOptions>(config.GetSection(MockDataOptions.SectionName));
        services.AddMemoryCache();

        // ── LLM: Gemini (cloud) + API chuẩn OpenAI (Ollama / vLLM / LM Studio tự host) ──
        services.AddHttpClient<GeminiLlmClient>((sp, http) =>
        {
            var gemini = sp.GetRequiredService<IOptions<GeminiOptions>>().Value;
            http.BaseAddress = BaseUri(gemini.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(gemini.TimeoutSeconds);
        });
        services.AddHttpClient<OpenAiCompatibleLlmClient>((sp, http) =>
        {
            var local = sp.GetRequiredService<IOptions<LocalLlmOptions>>().Value;
            http.BaseAddress = BaseUri(local.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(local.TimeoutSeconds);
        });
        services.AddTransient<ILlmClient>(sp => sp.GetRequiredService<GeminiLlmClient>());
        services.AddTransient<ILlmClient>(sp => sp.GetRequiredService<OpenAiCompatibleLlmClient>());

        // ── Chỉ đường thời gian thực (SerpApi). SerpApi nhận api_key qua query string →
        //    RemoveAllLoggers để HttpClient không ghi URL (chứa key) vào log. ──
        services.AddHttpClient<IDirectionsService, SerpApiDirectionsClient>((sp, http) =>
        {
            var serp = sp.GetRequiredService<IOptions<SerpApiOptions>>().Value;
            http.BaseAddress = BaseUri(serp.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(serp.TimeoutSeconds);
        }).RemoveAllLoggers();

        // ── Giọng đọc phía server (Gemini TTS stream) – dùng chung Gemini:ApiKey/BaseUrl ──
        services.AddSingleton<ISpeechStore, MemorySpeechStore>();
        services.AddHttpClient<ITextToSpeech, GeminiTtsClient>((sp, http) =>
        {
            http.BaseAddress = BaseUri(sp.GetRequiredService<IOptions<GeminiOptions>>().Value.BaseUrl);
            http.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<TtsOptions>>().Value.TimeoutSeconds);
        });

        // ── Hội thoại: bộ nhớ trong (1 instance). Nhiều instance → thay bằng Redis. ──
        services.AddSingleton<IConversationStore, MemoryConversationStore>();

        // ── Backend: mock (dữ liệu giả lập từ địa điểm thật). Khi Backend công bố .proto → GrpcParkingBackendClient. ──
        services.AddSingleton<IParkingBackendClient, MockParkingBackendClient>();
        return services;
    }

    private static Uri BaseUri(string url) => new(url.EndsWith('/') ? url : url + "/");
}
