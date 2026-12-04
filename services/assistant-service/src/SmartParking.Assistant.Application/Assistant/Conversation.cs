using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Assistant;

public sealed class Conversation(string id, string? userId)
{
    private const int MaxPendingActions = 5;

    public string Id { get; } = id;
    public string? UserId { get; } = userId;

    /// <summary>Provider-neutral history (switching LLM provider mid-conversation still works).</summary>
    public IReadOnlyList<LlmMessage> Messages { get; private set; } = [];

    public Dictionary<string, PendingAction> PendingActions { get; } = new();

    /// <summary>Drafts replaced by a corrected one: their card still shows on screen, so a tap must say so instead of booking.</summary>
    public List<string> SupersededDrafts { get; } = [];

    /// <summary>Reservation drafts shown by the previous chat turn – the ones a correction in this turn replaces.</summary>
    public IReadOnlyList<string> PreviousTurnDrafts { get; set; } = [];

    /// <summary>A draft of this conversation was really executed (Confirm button): only then may a reply say a booking succeeded.</summary>
    public bool HasConfirmedAction { get; set; }

    internal bool GuestBookingHintShown { get; set; }

    /// <summary>The corrected sentence of an open "Ý bạn là …?" question: a typed "đúng" sends it on.</summary>
    public string? PendingCorrection { get; set; }

    /// <summary>The sentences the open "Ý bạn là …?" offered: sending one of them (chip or yes) is never asked again.</summary>
    public IReadOnlyList<string> OfferedCorrections { get; set; } = [];

    /// <summary>What the user is drafting (slot design 03/12). Only the orchestrator assigns it: with the history, or inside <see cref="Gate"/>.</summary>
    public TaskSlots Slots { get; set; } = new();

    /// <summary>Serialises requests of the same conversation (two tabs must not overwrite each other's history).</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void ReplaceHistory(List<LlmMessage> messages, int maxMessages)
    {
        // Trim from the start but always begin at a user text turn, never between a tool call and its result.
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

    /// <summary>Takes the draft off the open list and remembers it as replaced (only the latest few: cards older than that expired).</summary>
    public void Supersede(string actionId)
    {
        if (!PendingActions.Remove(actionId)) return;
        SupersededDrafts.Add(actionId);
        if (SupersededDrafts.Count > 2 * MaxPendingActions) SupersededDrafts.RemoveAt(0);
    }

}
