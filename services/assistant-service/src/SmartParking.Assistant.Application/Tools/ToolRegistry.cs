using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace SmartParking.Assistant.Application.Tools;

public sealed class ToolRegistry
{
    public const string NotAvailable = "NOT_AVAILABLE";

    private readonly Dictionary<string, AssistantTool> _tools;
    private readonly ILogger<ToolRegistry> _logger;

    /// <summary>
    /// Registers the tools by name and builds <see cref="InternalNames"/> from tool and parameter names that contain an underscore and
    /// squash to at least eight characters, so only names a reply could not plausibly use as ordinary words are guarded.
    /// </summary>
    /// <param name="tools">The tools the assistant may call.</param>
    /// <param name="logger">The logger used when a tool throws.</param>
    public ToolRegistry(IEnumerable<AssistantTool> tools, ILogger<ToolRegistry> logger)
    {
        _tools = tools.ToDictionary(t => t.Name);
        _logger = logger;
        InternalNames = _tools.Values
            .SelectMany(t => new[] { t.Name }.Concat((t.Parameters?["properties"] as JsonObject)?.Select(p => p.Key) ?? []))
            // One-word names ("navigate", "category") are ordinary English; short squashed ones ("sortby", "lotid") are too close to words
            .Where(n => n.Contains('_'))
            .Select(Assistant.ReplyGuard.Squash)
            .Where(n => n.Length >= 8)
            .ToHashSet();
    }

    /// <summary>Squashed tool and parameter names a reply must not show in any spelling (see <c>ReplyGuard.LeaksInternals</c>).</summary>
    public IReadOnlySet<string> InternalNames { get; }

    /// <summary>Guests can't "see" personal-data tools → the model can't call them by mistake.</summary>
    public IReadOnlyList<AssistantTool> GetAvailable(bool isAuthenticated) =>
        _tools.Values.Where(t => t.IsEnabled && (isAuthenticated || !t.RequiresAuthentication)).ToList();

    public async Task<ToolResult> InvokeAsync(Llm.LlmToolCall call, ToolContext context, CancellationToken ct)
    {
        if (!_tools.TryGetValue(call.Name, out var tool))
            return ToolResult.Error("UNKNOWN_TOOL", $"Không có công cụ '{call.Name}'.");

        if (tool.RequiresAuthentication && !context.IsAuthenticated)
            return ToolResult.Error("NOT_AUTHENTICATED", "Người dùng chưa đăng nhập. Hãy hướng dẫn họ đăng nhập để dùng chức năng này.");

        try
        {
            return WithRecoveryHint(await tool.InvokeAsync(new ToolArguments(call.Arguments), context, ct), context);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (BackendSessionExpiredException)
        {
            throw;   // the API answers 401 so the frontend refreshes the token and resends the question
        }
        catch (BackendRejectedException ex)
        {
            return ToolResult.Error(ex.ErrorCode, ex.Message);   // the Backend's own reason (e.g. RATE_LIMITED), already worded for users
        }
        catch (BackendFeatureUnavailableException ex)
        {
            // Not a failure, so no "try again"; worded for the user because the model repeats it
            return ToolResult.Error(NotAvailable,
                $"Xin lỗi bạn nhé, phần {ex.Feature} mình chưa hỗ trợ được vì hệ thống đang hoàn thiện tính năng này. Bạn quay lại sau ít hôm nha!");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tool {Tool} failed (conversation {ConversationId})", call.Name, context.ConversationId);
            // Worded for the user: the fine-tuned model repeats tool error messages verbatim
            return ToolResult.Error("BACKEND_ERROR", "Hệ thống đang gặp sự cố khi lấy dữ liệu, bạn vui lòng thử lại sau ít phút nhé.");
        }
    }

    /// <summary>
    /// Two errors caused by the MODEL guessing arguments (not by the user): say how to self-correct so the model retries within the turn,
    /// instead of showing the user a confusing error.
    /// </summary>
    private static ToolResult WithRecoveryHint(ToolResult result, ToolContext context) => result.ErrorCode switch
    {
        // The hint goes in next_step, never in the message: the model reads messages to users verbatim (26/11 leak → generic reply)
        "LOT_NOT_FOUND" => ToolResult.Error("LOT_NOT_FOUND", result.ErrorMessage!,
            "lot_id phải lấy từ kết quả tool, không tự đoán: gọi get_parking_lots với area_keyword là tên bãi người dùng nói, rồi gọi lại với lot_id trong kết quả."),
        "START_IN_PAST" => ToolResult.Error("START_IN_PAST",
            $"{result.ErrorMessage} Bây giờ là {VietnamTime.Format(context.Now)}, bạn chọn giờ khác giúp mình nhé.",
            $"\"mai\" là ngày {context.Now.AddDays(1):dd/MM/yyyy}. Nếu người dùng nói giờ trong tương lai, tính lại start_time theo mốc này rồi gọi lại; " +
            "nếu họ thật sự nói giờ đã qua, hỏi lại giờ khác."),
        _ => result
    };
}
