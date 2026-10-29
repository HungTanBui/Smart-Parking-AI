namespace SmartParking.Assistant.Application.Abstractions.Speech;

/// <summary>
/// Speaks only sentences THE ASSISTANT PRODUCED: each reply is registered and gets a random speechId.
/// The TTS endpoint never accepts arbitrary text → nobody can use the server as a free TTS service.
/// </summary>
public interface ISpeechStore
{
    /// <param name="owner">Who may play it back (the caller's IP): a leaked speechId does not let someone else hear a reply.</param>
    string Register(string text, string? owner = null);

    /// <summary>The text, or null when the id is unknown, expired or registered for another owner.</summary>
    string? GetText(string speechId, string? owner = null);

    byte[]? GetAudio(string spokenText);

    void SetAudio(string spokenText, byte[] audio);
}
