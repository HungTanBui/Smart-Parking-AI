namespace SmartParking.Assistant.Application.Speech;

/// <summary>Audio format sent to the frontend: 16-bit PCM, 24 kHz, mono (played directly with Web Audio).</summary>
public static class SpeechAudioFormat
{
    public const int SampleRate = 24000;
    public const string ContentType = "audio/L16; rate=24000; channels=1";
}
