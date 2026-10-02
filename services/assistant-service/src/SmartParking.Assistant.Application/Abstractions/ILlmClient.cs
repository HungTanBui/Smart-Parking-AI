using System.Text.Json.Nodes;

namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>Một nhà cung cấp LLM (Gemini, Ollama/vLLM tự host...).</summary>
public interface ILlmClient
{
    /// <summary>Tên dùng trong cấu hình Llm:Providers (vd "Gemini", "Local").</summary>
    string Name { get; }

    bool IsConfigured { get; }

    Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct);
}
