using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace SmartParking.Assistant.Application.Tools;

/// <summary>
/// Một "function" mà Gemini có thể gọi. Khai báo (tên, mô tả, schema) và xử lý nằm cùng một class
/// để không bao giờ lệch nhau.
/// </summary>
public abstract class AssistantTool
{
    public abstract string Name { get; }
    public abstract string Description { get; }

    /// <summary>JSON schema tham số; null nếu tool không có tham số.</summary>
    public virtual JsonObject? Parameters => null;

    /// <summary>Tool truy cập dữ liệu cá nhân → chỉ khai báo cho model khi người dùng đã đăng nhập.</summary>
    public virtual bool RequiresAuthentication => false;

    /// <summary>false khi tool phụ thuộc dịch vụ chưa cấu hình (vd. chưa có SerpApi key) → không khai báo cho model.</summary>
    public virtual bool IsEnabled => true;

    public abstract Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct);
}

public enum AssistantChannel { Text, Voice }

public sealed class ToolContext
{
    public required string ConversationId { get; init; }

    /// <summary>Lấy từ JWT. Tool KHÔNG BAO GIỜ nhận userId từ tham số của model.</summary>
    public string? UserId { get; init; }
    public bool IsAuthenticated => UserId is not null;

    /// <summary>Vị trí do thiết bị gửi lên (GPS/địa chỉ nhập tay). Model không được tự tạo toạ độ.</summary>
    public GeoPoint? Location { get; init; }

    public AssistantChannel Channel { get; init; }
    public required DateTimeOffset Now { get; init; }
    public required TimeSpan PendingActionTtl { get; init; }

    public string RequireUserId() =>
        UserId ?? throw new InvalidOperationException("Tool yêu cầu đăng nhập nhưng không có UserId.");
}

/// <summary>Đọc tham số model trả về một cách "khoan dung" (số có thể đến dạng 1.0 hoặc "1").</summary>
public sealed class ToolArguments(JsonObject? raw)
{
    public JsonObject Raw { get; } = raw ?? new JsonObject();

    public string? GetString(string name) => Raw[name] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    public double? GetDouble(string name) => Raw[name] switch
    {
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<string>(out var s)
                         && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    public int? GetInt(string name) => GetDouble(name) is { } d ? (int)Math.Round(d) : null;

    public bool? GetBool(string name) => Raw[name] switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed) => parsed,
        _ => null
    };

    public DateTimeOffset? GetDateTime(string name) =>
        VietnamTime.TryParse(GetString(name), out var value) ? value : null;
}

/// <summary>Nút/hành động để frontend render (chỉ đường, gặp nhân viên...). URL do server sinh, không do model.</summary>
public sealed record AssistantAction(string Type, string Label, string? Url = null, int? LotId = null)
{
    public static AssistantAction Navigate(ParkingLotInfo lot) =>
        new("navigate", $"Chỉ đường đến {lot.Name}", GoogleMaps.DirectionsUrl(lot.Latitude, lot.Longitude), lot.Id);

    /// <summary>Frontend TỰ MỞ Google Maps (sau khi đọc xong câu trả lời). Chỉ sinh ra khi người dùng ra lệnh dẫn đường.</summary>
    public static AssistantAction StartNavigation(ParkingLotInfo lot, string travelMode) =>
        new("start_navigation", $"Dẫn đường đến {lot.Name}", GoogleMaps.NavigateUrl(lot.Latitude, lot.Longitude, travelMode), lot.Id);

    /// <summary>Frontend nhúng iframe bản đồ tuyến đường ngay trong khung chat.</summary>
    public static AssistantAction RouteMap(ParkingLotInfo lot, string embedUrl) =>
        new("route_map", $"Bản đồ đường đến {lot.Name}", embedUrl, lot.Id);

    public static AssistantAction ContactSupport(string contact) =>
        new("contact_support", "Gặp nhân viên hỗ trợ", Url: null) { Detail = contact };

    public string? Detail { get; init; }
}

public enum PendingActionKind { CreateReservation, CancelReservation }

/// <summary>
/// Bản nháp thao tác ghi dữ liệu. SRS 6.4: "assistant prepares a draft that the user confirms" –
/// chỉ được thực thi khi người dùng bấm xác nhận trên màn hình (endpoint confirm), không bao giờ do model tự thực thi.
/// </summary>
public sealed record PendingAction(
    string Id,
    PendingActionKind Kind,
    string UserId,
    string Summary,
    DateTimeOffset ExpiresAt,
    ReservationRequest? Reservation = null,
    int? ReservationId = null)
{
    public static string NewId() => Guid.NewGuid().ToString("N")[..12];
}

public sealed record EscalationInfo(string Category, string Reason, string SupportContact);

public sealed class ToolResult
{
    public required bool Success { get; init; }
    public object? Data { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<AssistantAction> Actions { get; init; } = [];
    public PendingAction? PendingAction { get; init; }
    public EscalationInfo? Escalation { get; init; }

    public string Status => !Success ? "error" : PendingAction is not null ? "awaiting_user_confirmation" : "ok";

    public static ToolResult Ok(object data, IReadOnlyList<AssistantAction>? actions = null) =>
        new() { Success = true, Data = data, Actions = actions ?? [] };

    public static ToolResult Error(string code, string message) =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message };

    public static ToolResult AwaitingConfirmation(PendingAction pending, object data) =>
        new() { Success = true, Data = data, PendingAction = pending };

    /// <summary>Payload gửi lại cho Gemini trong functionResponse (phải là JSON object).</summary>
    public JsonObject ToModelPayload()
    {
        if (!Success)
            return new JsonObject { ["status"] = Status, ["error_code"] = ErrorCode, ["message"] = ErrorMessage };

        return new JsonObject
        {
            ["status"] = Status,
            ["data"] = JsonSerializer.SerializeToNode(Data, ToolJson.Options)
        };
    }
}

public static class ToolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

public readonly record struct SchemaProperty(string Name, JsonObject Schema, bool IsRequired);

/// <summary>Builder gọn cho OpenAPI-subset schema mà Gemini function calling chấp nhận.</summary>
public static class JsonSchema
{
    public static JsonObject ObjectOf(params SchemaProperty[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var p in properties)
        {
            props[p.Name] = p.Schema;
            if (p.IsRequired) required.Add(p.Name);
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    public static SchemaProperty Required(string name, JsonObject schema) => new(name, schema, true);
    public static SchemaProperty Optional(string name, JsonObject schema) => new(name, schema, false);

    public static JsonObject Text(string description, params string[] allowedValues)
    {
        var schema = new JsonObject { ["type"] = "string", ["description"] = description };
        if (allowedValues.Length > 0)
            schema["enum"] = new JsonArray(allowedValues.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
        return schema;
    }

    public static JsonObject Integer(string description) => new() { ["type"] = "integer", ["description"] = description };
    public static JsonObject Number(string description) => new() { ["type"] = "number", ["description"] = description };
    public static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };
}
