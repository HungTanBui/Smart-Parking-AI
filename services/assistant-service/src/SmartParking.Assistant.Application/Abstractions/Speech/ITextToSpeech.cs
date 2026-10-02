namespace SmartParking.Assistant.Application.Abstractions.Speech;

/// <summary>Đọc văn bản thành âm thanh dạng stream theo <see cref="Application.Speech.SpeechAudioFormat"/>.</summary>
public interface ITextToSpeech
{
    bool IsConfigured { get; }

    /// <exception cref="TtsUnavailableException">Mọi model TTS đều lỗi / chưa cấu hình.</exception>
    Task<ISpeechStream> OpenAsync(string text, CancellationToken ct);
}

public interface ISpeechStream : IDisposable
{
    /// <summary>Model đã sinh âm thanh (ghi vào header để theo dõi).</summary>
    string Model { get; }

    IAsyncEnumerable<byte[]> ReadChunksAsync(CancellationToken ct);
}
