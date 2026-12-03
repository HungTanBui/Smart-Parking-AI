using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Infrastructure.Persistence;

/// <summary>
/// In-memory conversation store keyed by (userId, conversationId) → user A can't read/continue user B's conversation.
/// Several instances need Redis (the SRS already has Redis) – only this class changes.
/// </summary>
public sealed partial class MemoryConversationStore(IMemoryCache cache, IOptions<AssistantOptions> options) : IConversationStore
{
    private readonly TimeSpan _ttl = TimeSpan.FromMinutes(options.Value.ConversationTtlMinutes);

    public Conversation GetOrCreate(string? conversationId, string? userId)
    {
        if (conversationId is not null && Find(conversationId, userId) is { } existing)
            return existing;

        var conversation = new Conversation(Guid.NewGuid().ToString("N"), userId);
        cache.Set(Key(conversation.Id, userId), conversation, new MemoryCacheEntryOptions { SlidingExpiration = _ttl });
        return conversation;
    }

    public Conversation? Find(string conversationId, string? userId)
    {
        if (!IdPattern().IsMatch(conversationId)) return null;
        return cache.TryGetValue(Key(conversationId, userId), out Conversation? conversation) ? conversation : null;
    }

    public bool Remove(string conversationId, string? userId)
    {
        if (Find(conversationId, userId) is null) return false;
        cache.Remove(Key(conversationId, userId));
        return true;
    }

    private static string Key(string conversationId, string? userId) => $"conv:{userId ?? "anonymous"}:{conversationId}";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex IdPattern();
}
