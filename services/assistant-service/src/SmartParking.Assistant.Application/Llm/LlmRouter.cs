using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Llm;

/// <summary>
/// Picks the LLM provider in Llm:Providers order; a failing provider (down, overloaded, timeout...) hands over to the next.
/// History is provider-neutral, so the provider can change even in the middle of a turn.
/// To keep data on the server ALWAYS: set Llm:Providers = ["Local"].
/// </summary>
public sealed class LlmRouter(IEnumerable<ILlmClient> clients, IOptions<LlmOptions> options, ILogger<LlmRouter> logger)
{
    private readonly Dictionary<string, ILlmClient> _clients = clients.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> AvailableProviders => _clients.Keys.ToList();

    /// <param name="providerOverride">Development only (header X-Dev-Llm-Provider), for comparing providers.</param>
    public async Task<LlmResponse> GenerateAsync(LlmRequest request, string? providerOverride, CancellationToken ct)
    {
        var chain = providerOverride is not null ? [providerOverride] : options.Value.EffectiveProviders;
        var candidates = chain
            .Select(name => _clients.GetValueOrDefault(name))
            .OfType<ILlmClient>()
            .Where(c => c.IsConfigured)
            .ToList();

        if (candidates.Count == 0)
            throw new LlmException(LlmErrorKind.NotConfigured,
                $"No LLM provider configured in the chain [{string.Join(", ", chain)}].");

        LlmException? lastError = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            try
            {
                return await candidates[i].GenerateAsync(request, ct);
            }
            catch (LlmException ex) when (i < candidates.Count - 1)
            {
                logger.LogWarning("LLM provider {Provider} failed ({Kind}): {Message} → switching to {Next}",
                    candidates[i].Name, ex.Kind, ex.Message, candidates[i + 1].Name);
                lastError = ex;
            }
        }

        throw lastError!;   // unreachable: the loop either returns or throws at the last provider
    }
}
