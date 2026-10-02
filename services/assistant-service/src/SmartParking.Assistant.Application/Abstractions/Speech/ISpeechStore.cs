namespace SmartParking.Assistant.Application.Abstractions.Speech;

/// <summary>
/// Chỉ đọc những câu DO TRỢ LÝ TẠO RA: mỗi câu trả lời được đăng ký và nhận một speechId ngẫu nhiên.
/// Endpoint TTS không nhận văn bản tuỳ ý → không ai dùng được server như một dịch vụ TTS miễn phí.
/// </summary>
public interface ISpeechStore
{
    string Register(string text);

    string? GetText(string speechId);

    byte[]? GetAudio(string spokenText);

    void SetAudio(string spokenText, byte[] audio);
}
