namespace SmartParking.Assistant.Application.Abstractions.Speech;

/// <summary>
/// Speaks only sentences THE ASSISTANT PRODUCED: each reply is registered and gets a random speechId.
/// The TTS endpoint never accepts arbitrary text → nobody can use the server as a free TTS service.
/// </summary>
public interface ISpeechStore
{
    string Register(string text);

    string? GetText(string speechId);

    byte[]? GetAudio(string spokenText);

    void SetAudio(string spokenText, byte[] audio);
}
