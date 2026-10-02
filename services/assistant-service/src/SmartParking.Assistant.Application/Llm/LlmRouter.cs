using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Llm;

/// <summary>
/// Chọn nhà cung cấp LLM theo thứ tự Llm:Providers; provider lỗi (không chạy, quá tải, timeout...) thì chuyển provider kế.
/// Vì history ở định dạng trung lập nên có thể đổi provider ngay giữa một lượt hội thoại.
/// Muốn dữ liệu KHÔNG BAO GIỜ ra khỏi server: đặt Llm:Providers = ["Local"].
/// </summary>
public sealed class LlmRouter(IEnumerable<ILlmClient> clients, IOptions<LlmOptions> options, ILogger<LlmRouter> logger)
{
    private readonly Dictionary<string, ILlmClient> _clients = clients.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> AvailableProviders => _clients.Keys.ToList();

    /// <param name="providerOverride">Chỉ dùng ở Development (header X-Dev-Llm-Provider) để so sánh provider.</param>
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
                $"Không có LLM provider nào được cấu hình trong chuỗi [{string.Join(", ", chain)}].");

        LlmException? lastError = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            try
            {
                return await candidates[i].GenerateAsync(request, ct);
            }
            catch (LlmException ex) when (i < candidates.Count - 1)
            {
                logger.LogWarning("LLM provider {Provider} lỗi ({Kind}): {Message} → chuyển sang {Next}",
                    candidates[i].Name, ex.Kind, ex.Message, candidates[i + 1].Name);
                lastError = ex;
            }
        }

        throw lastError!;   // không tới được: vòng lặp hoặc return hoặc ném lỗi ở provider cuối
    }
}
