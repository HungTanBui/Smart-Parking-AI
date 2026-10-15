using System.Text.Json.Nodes;

namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>An LLM provider (self-hosted Ollama/vLLM...).</summary>
public interface ILlmClient
{
    /// <summary>Name used in the Llm:Providers setting (e.g. "Local").</summary>
    string Name { get; }

    bool IsConfigured { get; }

    Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct);
}
