namespace SmartParking.Assistant.Application.Abstractions;

/// <summary>
/// Stores conversations (message history + drafts awaiting confirmation) by conversationId.
/// In-memory today (single instance); with several instances swap in Redis – Infrastructure only.
/// </summary>
public interface IConversationStore
{
    /// <summary>Gets the conversation of this very user, or creates one when the id is empty / unknown / owned by someone else.</summary>
    Conversation GetOrCreate(string? conversationId, string? userId);

    Conversation? Find(string conversationId, string? userId);

    bool Remove(string conversationId, string? userId);
}
