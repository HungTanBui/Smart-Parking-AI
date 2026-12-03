namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>Self-hosted model status: "ready" | "model_missing" | "offline" | "error" | "not_configured".</summary>
public sealed record LlmHealth(string Model, string State);

/// <summary>Quick check that the LLM server is alive and the model is loaded (test page / monitoring); generates nothing.</summary>
public interface ILlmHealthCheck
{
    Task<LlmHealth> CheckAsync(CancellationToken ct);
}
