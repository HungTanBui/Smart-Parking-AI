namespace SmartParking.Assistant.Application.Abstractions.Speech;

/// <summary>Turns text into streamed audio in <see cref="Application.Speech.SpeechAudioFormat"/>.</summary>
public interface ITextToSpeech
{
    bool IsConfigured { get; }

    /// <exception cref="TtsUnavailableException">Every TTS model failed / is not configured.</exception>
    Task<ISpeechStream> OpenAsync(string text, CancellationToken ct);
}

/// <summary>
/// A voice provider (Azure, Piper...) – implemented in Infrastructure. <see cref="Application.Speech.TtsRouter"/>
/// picks them in Tts:Providers order. Returned audio MUST match <see cref="Application.Speech.SpeechAudioFormat"/>.
/// </summary>
public interface ITextToSpeechProvider
{
    string Name { get; }

    bool IsConfigured { get; }

    /// <exception cref="TtsUnavailableException">The provider failed before sending any byte (bad key, quota, overload...).</exception>
    Task<ISpeechStream> OpenAsync(string text, CancellationToken ct);
}

public interface ISpeechStream : IDisposable
{
    /// <summary>Model that produced the audio (sent as a header for monitoring).</summary>
    string Model { get; }

    IAsyncEnumerable<byte[]> ReadChunksAsync(CancellationToken ct);
}
