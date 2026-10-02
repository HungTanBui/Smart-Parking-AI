namespace SmartParking.Assistant.Infrastructure.Configuration;

/// <summary>
/// Model tự host qua API chuẩn OpenAI (/v1/chat/completions): Ollama, vLLM, LM Studio, llama.cpp server...
/// </summary>
public sealed class LocalLlmOptions
{
    public const string SectionName = "LocalLlm";

    /// <summary>Ollama: http://localhost:11434/v1/ · vLLM: http://host:8000/v1/</summary>
    public string BaseUrl { get; set; } = "http://localhost:11434/v1/";

    /// <summary>Tên model trên server, vd "qwen2.5:7b" (Ollama) hoặc model fine-tune "smartparking-qwen".</summary>
    public string Model { get; set; } = "qwen2.5:7b";

    /// <summary>Ollama không cần; vLLM/LM Studio có thể yêu cầu.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Model chạy CPU có thể chậm – đặt rộng hơn Gemini.</summary>
    public int TimeoutSeconds { get; set; } = 90;
    public double Temperature { get; set; } = 0.2;
    public int MaxTokens { get; set; } = 1024;

    /// <summary>
    /// JSON object gộp thêm vào body request cho tham số riêng của từng server,
    /// vd vLLM + Qwen3: "{\"chat_template_kwargs\":{\"enable_thinking\":false}}".
    /// (Ollama: cửa sổ ngữ cảnh đặt trong Modelfile – xem DevTools/llm/Modelfile.)
    /// </summary>
    public string ExtraBodyJson { get; set; } = "";
}

public sealed class GeminiOptions
{
    public const string SectionName = "Gemini";

    /// <summary>Đặt qua user-secrets hoặc biến môi trường Gemini__ApiKey. Không commit vào appsettings.</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>
    /// Danh sách model theo thứ tự ưu tiên. Model đầu quá tải (503/429), bị gỡ (404) hoặc timeout
    /// → chuyển ngay sang model kế tiếp thay vì retry đúng model đang quá tải.
    /// Để trống thì dùng <see cref="DefaultModels"/>. (Không gán default vào list: config binder sẽ append thêm.)
    /// </summary>
    public List<GeminiModelOptions> Models { get; set; } = [];

    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/";

    /// <summary>Timeout cho MỖI lần gọi 1 model (hết giờ → sang model sau).</summary>
    public int TimeoutSeconds { get; set; } = 12;

    /// <summary>Số lần retry lại CÙNG model trước khi chuyển model khác.</summary>
    public int MaxRetriesPerModel { get; set; } = 0;

    public double Temperature { get; set; } = 0.2;
    public int MaxOutputTokens { get; set; } = 1024;

    /// <summary>Đo 30/09/2026 với payload có tool: 3.5-flash-lite ~0.9s; 3.1-flash-lite 1.5–4s; 3.8-flash 3–16s và hay 503.</summary>
    public static IReadOnlyList<GeminiModelOptions> DefaultModels { get; } =
    [
        new() { Name = "gemini-3.5-flash-lite", ThinkingLevel = "low" },
        new() { Name = "gemini-3.1-flash-lite", ThinkingBudget = 0 },
        new() { Name = "gemini-3.8-flash", ThinkingBudget = 0 }
    ];

    public IReadOnlyList<GeminiModelOptions> EffectiveModels =>
        Models.Where(m => !string.IsNullOrWhiteSpace(m.Name)).ToList() is { Count: > 0 } configured ? configured : DefaultModels;
}

/// <summary>
/// Mỗi thế hệ model nhận kiểu cấu hình thinking khác nhau: có model chỉ nhận thinkingLevel
/// (gửi thinkingBudget sẽ bị 400), có model nhận thinkingBudget. Chỉ đặt MỘT trong hai.
/// </summary>
public sealed class GeminiModelOptions
{
    public string Name { get; set; } = "";
    public int? ThinkingBudget { get; set; }
    public string? ThinkingLevel { get; set; }
}

public sealed class SerpApiOptions
{
    public const string SectionName = "SerpApi";

    /// <summary>Đặt qua user-secrets (SerpApi:ApiKey). Để trống → tool chỉ đường bị ẩn khỏi model.</summary>
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://serpapi.com/";
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Cache kết quả chỉ đường theo (vị trí làm tròn ~100m, bãi, phương tiện) để tiết kiệm quota và giảm độ trễ.</summary>
    public int CacheMinutes { get; set; } = 5;
    public string Language { get; set; } = "vi";
    public string Country { get; set; } = "vn";
}

/// <summary>Dữ liệu giả lập của MockParkingBackendClient.</summary>
public sealed class MockDataOptions
{
    public const string SectionName = "MockData";

    /// <summary>
    /// null = mỗi lần khởi động sinh bộ dữ liệu khác (seed được ghi ra log).
    /// Đặt số cố định (vd 42) để tái hiện đúng bộ dữ liệu khi debug/test.
    /// </summary>
    public int? Seed { get; set; }

    /// <summary>Thêm ~88 bãi xe thật (Google Maps) quanh 5 cơ sở ĐH FPT với thuộc tính ngẫu nhiên.</summary>
    public bool IncludeRealPlaces { get; set; } = true;

    /// <summary>Thêm bãi đỗ tại chính 5 cơ sở ĐH FPT (Hà Nội, TP.HCM, Đà Nẵng, Cần Thơ, Quy Nhơn).</summary>
    public bool IncludeCampusLots { get; set; } = true;

    /// <summary>Đường dẫn catalog (tương đối thư mục chạy app).</summary>
    public string CatalogPath { get; set; } = "Backend/Mock/Data/real-parking-places.json";
}
