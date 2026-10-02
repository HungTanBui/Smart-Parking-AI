using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SmartParking.Assistant.Application;

public static class DependencyInjection
{
    /// <summary>Use case của trợ lý: bộ tool (function calling), chuỗi LLM, điều phối hội thoại, dự phòng.</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AssistantOptions>(config.GetSection(AssistantOptions.SectionName));
        services.Configure<LlmOptions>(config.GetSection(LlmOptions.SectionName));
        services.Configure<GoogleMapsOptions>(config.GetSection(GoogleMapsOptions.SectionName));
        services.Configure<TtsOptions>(config.GetSection(TtsOptions.SectionName));

        services.AddSingleton<AssistantTool, SearchNearbyParkingLotsTool>();
        services.AddSingleton<AssistantTool, GetParkingLotsTool>();
        services.AddSingleton<AssistantTool, EstimateParkingFeeTool>();
        services.AddScoped<AssistantTool, GetDirectionsTool>();
        services.AddSingleton<AssistantTool, StartNavigationTool>();
        services.AddSingleton<AssistantTool, GetParkingPoliciesTool>();
        services.AddSingleton<AssistantTool, GetMyVehiclesTool>();
        services.AddSingleton<AssistantTool, FindMyCarTool>();
        services.AddSingleton<AssistantTool, GetMyReservationsTool>();
        services.AddSingleton<AssistantTool, PrepareReservationTool>();
        services.AddSingleton<AssistantTool, PrepareCancellationTool>();
        services.AddSingleton<AssistantTool, EscalateToHumanTool>();
        // Scoped vì GetDirectionsTool dùng IDirectionsService (typed HttpClient – không được giữ trong singleton).
        services.AddScoped<ToolRegistry>();

        // LLM: chuỗi provider theo Llm:Providers (vd ["Local", "Gemini"]); mỗi provider là một ILlmClient của Infrastructure.
        services.AddScoped<LlmRouter>();
        services.AddSingleton<PendingActionExecutor>();
        services.AddSingleton<FallbackResponder>();
        services.AddScoped<AssistantOrchestrator>();
        return services;
    }
}
