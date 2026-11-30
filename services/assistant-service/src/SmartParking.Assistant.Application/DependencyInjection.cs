using SmartParking.Assistant.Application.Knowledge;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SmartParking.Assistant.Application;

public static class DependencyInjection
{
    /// <summary>Assistant use cases: tool set (function calling), LLM chain, conversation orchestration, fallback.</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AssistantOptions>(config.GetSection(AssistantOptions.SectionName));
        services.Configure<LlmOptions>(config.GetSection(LlmOptions.SectionName));
        services.Configure<GoogleMapsOptions>(config.GetSection(GoogleMapsOptions.SectionName));
        services.Configure<TtsOptions>(config.GetSection(TtsOptions.SectionName));

        services.AddSingleton<IPolicyRetriever, PolicyRetriever>();
        services.AddSingleton<AssistantTool, SearchNearbyParkingLotsTool>();
        services.AddSingleton<AssistantTool, GetParkingLotsTool>();
        services.AddSingleton<AssistantTool, EstimateParkingFeeTool>();
        services.AddSingleton<AssistantTool, GetMonthlyPassQuoteTool>();
        services.AddSingleton<AssistantTool, PrepareMonthlyPassTool>();
        services.AddSingleton<AssistantTool, CompareParkingPlansTool>();
        services.AddSingleton<AssistantTool, CalculateTool>();
        services.AddSingleton<AssistantTool, GetMyParkingHistoryTool>();
        services.AddSingleton<AssistantTool, GetMyMonthlyPassesTool>();
        services.AddSingleton<AssistantTool, GetMyLoyaltyTool>();
        services.AddSingleton<AssistantTool, GetMyVouchersTool>();
        services.AddSingleton<AssistantTool, GetMyNotificationsTool>();
        services.AddSingleton<AssistantTool, PrepareRenewMonthlyPassTool>();
        services.AddSingleton<AssistantTool, PrepareCancelMonthlyPassTool>();
        services.AddScoped<AssistantTool, GetDirectionsTool>();
        services.AddSingleton<AssistantTool, StartNavigationTool>();
        services.AddSingleton<AssistantTool, GetParkingPoliciesTool>();
        services.AddSingleton<AssistantTool, GetMyVehiclesTool>();
        services.AddSingleton<AssistantTool, FindMyCarTool>();
        services.AddSingleton<AssistantTool, GetMyReservationsTool>();
        services.AddSingleton<AssistantTool, GetMyAccountTool>();
        services.AddSingleton<AssistantTool, PrepareReservationTool>();
        services.AddSingleton<AssistantTool, PrepareCancellationTool>();
        services.AddSingleton<AssistantTool, EscalateToHumanTool>();
        // Scoped because GetDirectionsTool uses IDirectionsService (typed HttpClient – must not be held by a singleton).
        services.AddScoped<ToolRegistry>();
        services.AddScoped<ToolCallRepair>();

        // LLM: provider chain from Llm:Providers (e.g. ["Local"]); each provider is an Infrastructure ILlmClient.
        services.AddScoped<LlmRouter>();
        // Speech: provider chain from Tts:Providers (e.g. ["Azure", "Piper"]); each provider is an ITextToSpeechProvider.
        services.AddTransient<ITextToSpeech, TtsRouter>();
        services.AddSingleton<PendingActionExecutor>();
        services.AddSingleton<FallbackResponder>();
        services.AddScoped<AssistantOrchestrator>();
        services.AddSingleton<LlmWarmupStatus>();
        services.AddScoped<LlmWarmup>();
        return services;
    }
}
