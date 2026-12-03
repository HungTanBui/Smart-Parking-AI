using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace SmartParking.Assistant.Application.Tools;

/// <summary>
/// A "function" the LLM can call. Declaration (name, description, schema) and handling live in one class
/// so they can never drift apart.
/// </summary>
public abstract class AssistantTool
{
    public abstract string Name { get; }
    public abstract string Description { get; }

    /// <summary>JSON schema of the parameters; null if the tool takes none.</summary>
    public virtual JsonObject? Parameters => null;

    /// <summary>The tool reads personal data → declared to the model only for signed-in users.</summary>
    public virtual bool RequiresAuthentication => false;

    /// <summary>false when the tool depends on an unconfigured service (e.g. no SerpApi key) → not declared to the model.</summary>
    public virtual bool IsEnabled => true;

    public abstract Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct);
}

public enum AssistantChannel { Text, Voice }

public sealed class ToolContext
{
    public required string ConversationId { get; init; }

    /// <summary>Taken from the JWT. A tool NEVER takes userId from the model's arguments.</summary>
    public string? UserId { get; init; }
    public bool IsAuthenticated => UserId is not null;

    /// <summary>Signed-in user's profile from Identity; null for guests, demo users or when Identity is down.</summary>
    public UserProfile? Profile { get; init; }

    /// <summary>Position sent by the device (GPS/typed address). The model must not make up coordinates.</summary>
    public GeoPoint? Location { get; init; }

    public AssistantChannel Channel { get; init; }

    /// <summary>The user's message of this turn – lets tools check when the model drifts (e.g. names an area but searches around GPS).</summary>
    public string? UserMessage { get; init; }

    public required DateTimeOffset Now { get; init; }
    public required TimeSpan PendingActionTtl { get; init; }

    public string RequireUserId() =>
        UserId ?? throw new InvalidOperationException("The tool requires sign-in but there is no UserId.");
}

/// <summary>Reads the model's arguments "leniently" (numbers may come as 1.0 or "1").</summary>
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
        JsonValue v when v.TryGetValue<long>(out var l) => l,   // value set by the server (e.g. ToolCallRepair fixing lot_id)
        JsonValue v when v.TryGetValue<int>(out var i) => i,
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

/// <summary>Button/action for the frontend to render (directions, contact staff...). URLs come from the server, never the model.</summary>
public sealed record AssistantAction(string Type, string Label, string? Url = null, int? LotId = null)
{
    public const string NavigateLabelPrefix = "Chỉ đường đến ";

    public static AssistantAction Navigate(ParkingLotInfo lot) =>
        new("navigate", NavigateLabelPrefix + lot.Name, GoogleMaps.DirectionsUrl(lot.Latitude, lot.Longitude), lot.Id);

    /// <summary>The frontend OPENS Google Maps itself (after reading the reply). Produced only when the user orders navigation.</summary>
    public static AssistantAction StartNavigation(ParkingLotInfo lot, string travelMode) =>
        new("start_navigation", $"Dẫn đường đến {lot.Name}", GoogleMaps.NavigateUrl(lot.Latitude, lot.Longitude, travelMode), lot.Id);

    /// <summary>The frontend embeds a route map iframe right in the chat.</summary>
    public static AssistantAction RouteMap(ParkingLotInfo lot, string embedUrl) =>
        new("route_map", $"Bản đồ đường đến {lot.Name}", embedUrl, lot.Id);

    public static AssistantAction ContactSupport(string contact) =>
        new("contact_support", "Gặp nhân viên hỗ trợ", Url: null) { Detail = contact };

    /// <summary>The frontend selects the slot on the lot's 2D/3D map (on that lot's page) or offers to open it.</summary>
    public static AssistantAction SelectSlot(ParkingLotInfo lot, LotSlot slot) =>
        new("select_slot", $"Xem ô {slot.Code}", Url: null, lot.Id) { LotCode = lot.Code, SlotCode = slot.Code, FloorNumber = slot.FloorNumber };

    /// <summary>
    /// The frontend opens its own payment page for the reservation in <see cref="Detail"/>. Never a URL: where the user pays is
    /// fixed by the frontend, so neither the model nor a tampered reply can send them to another page.
    /// </summary>
    public static AssistantAction OpenPayment(ReservationInfo reservation) =>
        new("open_payment", "Thanh toán", Url: null, reservation.LotId) { Detail = reservation.Code ?? reservation.Id.ToString() };

    /// <summary>
    /// The frontend opens the lot's booking page (/booking?lotId=<see cref="LotCode"/>), where the user reads and accepts the lot policy
    /// themselves. Never a URL and never an acceptance: the page and the consent stay the frontend's.
    /// </summary>
    public static AssistantAction OpenLotPolicy(ParkingLotInfo lot) =>
        new("open_lot_policy", $"Xem và đồng ý chính sách {lot.Name}", Url: null, lot.Id) { LotCode = lot.Code };

    /// <summary>The frontend opens the customer's Booking History page (/bookings) to view or cancel confirmed reservations.</summary>
    public static AssistantAction OpenBookings() =>
        new("open_bookings", "Xem lịch sử đặt chỗ", Url: null);

    /// <summary>A chip that sends <paramref name="value"/> as the user's next message when tapped ("Ý bạn là …?" answers).</summary>
    public static AssistantAction QuickReply(string label, string value) => new("quick_reply", label) { Detail = value };

    public string? Detail { get; init; }
    public string? LotCode { get; init; }
    public string? SlotCode { get; init; }
    public int? FloorNumber { get; init; }
}

public enum PendingActionKind { CreateReservation, CancelReservation, CreateMonthlyPass, RenewMonthlyPass, CancelMonthlyPass }

/// <summary>
/// A draft of a write operation. SRS 6.4: "assistant prepares a draft that the user confirms" –
/// executed only when the user taps confirm on screen (confirm endpoint), never by the model itself.
/// </summary>
public sealed record PendingAction(
    string Id,
    PendingActionKind Kind,
    string UserId,
    string Summary,
    DateTimeOffset ExpiresAt,
    ReservationRequest? Reservation = null,
    int? ReservationId = null,
    MonthlyPassRequest? MonthlyPass = null,
    string? TargetId = null,
    int? Months = null)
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

    /// <summary>
    /// Hint for the model (which tool to call next). Kept apart from <see cref="ErrorMessage"/> because the self-hosted model is fine-tuned
    /// to read the message verbatim to the user – the message must always be a sentence users can read.
    /// </summary>
    public string? NextStep { get; init; }

    public string Status => !Success ? "error" : PendingAction is not null ? "awaiting_user_confirmation" : "ok";

    public static ToolResult Ok(object data, IReadOnlyList<AssistantAction>? actions = null) =>
        new() { Success = true, Data = data, Actions = actions ?? [] };

    public static ToolResult Error(string code, string message, string? nextStep = null) =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message, NextStep = nextStep };

    public static ToolResult AwaitingConfirmation(PendingAction pending, object data) =>
        new() { Success = true, Data = data, PendingAction = pending };

    /// <summary>Payload sent back to the LLM as the tool result (must be a JSON object).</summary>
    public JsonObject ToModelPayload()
    {
        if (!Success)
        {
            var error = new JsonObject { ["status"] = Status, ["error_code"] = ErrorCode, ["message"] = ErrorMessage };
            if (NextStep is not null) error["next_step"] = NextStep;
            if (Data is not null) error["data"] = JsonSerializer.SerializeToNode(Data, ToolJson.Options);
            return error;
        }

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

/// <summary>Compact builder for JSON Schema (an OpenAPI subset) for function calling.</summary>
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
