using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Assistant;

public sealed class Conversation(string id, string? userId)
{
    private const int MaxPendingActions = 5;

    public string Id { get; } = id;
    public string? UserId { get; } = userId;

    /// <summary>History định dạng trung lập (đổi provider LLM giữa chừng vẫn dùng tiếp được).</summary>
    public IReadOnlyList<LlmMessage> Messages { get; private set; } = [];

    public Dictionary<string, PendingAction> PendingActions { get; } = new();

    /// <summary>Tuần tự hoá các request cùng một conversation (tránh 2 tab ghi history đè nhau).</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void ReplaceHistory(List<LlmMessage> messages, int maxMessages)
    {
        // Cắt từ đầu nhưng luôn bắt đầu ở một lượt user dạng text, không cắt giữa cặp tool call / tool result.
        var start = Math.Max(0, messages.Count - maxMessages);
        while (start < messages.Count && !messages[start].IsUserText) start++;
        Messages = messages.GetRange(start, messages.Count - start);
    }

    public void AddPendingAction(PendingAction action, DateTimeOffset now)
    {
        foreach (var expired in PendingActions.Values.Where(a => a.ExpiresAt <= now).Select(a => a.Id).ToList())
            PendingActions.Remove(expired);

        PendingActions[action.Id] = action;

        while (PendingActions.Count > MaxPendingActions)
            PendingActions.Remove(PendingActions.Values.MinBy(a => a.ExpiresAt)!.Id);
    }

}
