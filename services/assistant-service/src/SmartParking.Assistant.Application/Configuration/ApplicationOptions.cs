namespace SmartParking.Assistant.Application.Configuration;

/// <summary>Chọn nhà cung cấp LLM.</summary>
public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    /// <summary>
    /// Thứ tự ưu tiên, vd ["Local", "Gemini"]: thử model tự host trước, lỗi thì dùng Gemini.
    /// ["Local"] = dữ liệu hội thoại không bao giờ rời server. Trống → ["Gemini"].
    /// </summary>
    public List<string> Providers { get; set; } = [];

    public IReadOnlyList<string> EffectiveProviders =>
        Providers.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() is { Count: > 0 } configured ? configured : ["Gemini"];
}

public sealed class GoogleMapsOptions
{
    public const string SectionName = "GoogleMaps";

    /// <summary>
    /// Key Google Maps Embed API (tuỳ chọn). Key này ĐƯỢC gửi xuống trình duyệt (iframe) nên phải giới hạn
    /// theo HTTP referrer trong Google Cloud Console. Để trống → dùng dạng nhúng không key (dev/demo).
    /// </summary>
    public string EmbedApiKey { get; set; } = "";
}

public sealed class AssistantOptions
{
    public const string SectionName = "Assistant";

    public int MaxToolRoundsPerTurn { get; set; } = 5;
    public int MaxHistoryMessages { get; set; } = 30;
    public int MaxMessageLength { get; set; } = 2000;
    public int ConversationTtlMinutes { get; set; } = 30;
    public int PendingActionTtlMinutes { get; set; } = 15;
    public double DefaultSearchRadiusKm { get; set; } = 5;
    public double MaxSearchRadiusKm { get; set; } = 20;

    /// <summary>Trả thêm tool trace trong response. Chỉ bật ở Development.</summary>
    public bool IncludeDebugInfo { get; set; }

    public string SupportContact { get; set; } = "";
}

/// <summary>Giọng đọc phía server (Gemini TTS, dùng chung Gemini:ApiKey) – người dùng không cần cài giọng tiếng Việt.</summary>
public sealed class TtsOptions
{
    public const string SectionName = "Tts";

    public bool Enabled { get; set; } = true;

    /// <summary>Thứ tự ưu tiên; model đầu lỗi (trước khi phát byte nào) thì chuyển model sau. Trống → <see cref="DefaultModels"/>.</summary>
    public List<string> Models { get; set; } = [];

    /// <summary>Giọng dựng sẵn của Gemini (Kore, Puck, Charon, Aoede, Leda...).</summary>
    public string Voice { get; set; } = "Kore";

    /// <summary>Giới hạn độ dài 1 lần đọc (cắt ở cuối câu) để kiểm soát chi phí.</summary>
    public int MaxChars { get; set; } = 600;

    /// <summary>Thời gian tối đa cho cả lượt stream âm thanh.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>speechId còn hiệu lực bao lâu sau câu trả lời.</summary>
    public int SpeechTtlMinutes { get; set; } = 10;

    /// <summary>Cache âm thanh đã tạo (câu lặp lại không tốn quota).</summary>
    public int AudioCacheMinutes { get; set; } = 60;

    /// <summary>Đo 30/09/2026 (stream): flash-lite-tts có âm thanh đầu sau ~1,4s; flash-tts ~1,7s.</summary>
    public static IReadOnlyList<string> DefaultModels { get; } = ["gemini-3.8-flash-lite-tts", "gemini-3.8-flash-tts"];

    public IReadOnlyList<string> EffectiveModels =>
        Models.Where(m => !string.IsNullOrWhiteSpace(m)).ToList() is { Count: > 0 } configured ? configured : DefaultModels;
}
