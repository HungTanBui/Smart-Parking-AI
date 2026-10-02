namespace SmartParking.Assistant.Application.Speech;

/// <summary>Định dạng âm thanh trả cho frontend: PCM 16-bit, 24 kHz, mono (phát trực tiếp bằng Web Audio).</summary>
public static class SpeechAudioFormat
{
    public const int SampleRate = 24000;
    public const string ContentType = "audio/L16; rate=24000; channels=1";
}
