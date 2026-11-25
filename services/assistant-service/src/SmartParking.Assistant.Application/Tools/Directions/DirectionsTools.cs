using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.Directions;

internal static class TravelModes
{
    public static readonly string[] Allowed = ["driving", "two_wheeler", "transit", "walking"];

    /// <summary>
    /// travel_mode from the tool call, else from the user's words: the model (trained on car trips only) and DirectionsGuard
    /// leave it out, so "đi xe máy tới…" was answered for a car.
    /// </summary>
    public static string Resolve(string? argument, string? userMessage)
    {
        if (Allowed.Contains(argument)) return argument!;
        var folded = TextSearch.Fold(userMessage);
        return folded.Contains("xe may") ? "two_wheeler"
            : folded.Contains("di bo") ? "walking"
            : folded.Contains("xe buyt") || folded.Contains("metro") ? "transit"
            : "driving";
    }

    public static TravelMode ToDirections(string mode) => mode switch
    {
        "two_wheeler" => TravelMode.TwoWheeler,
        "transit" => TravelMode.Transit,
        "walking" => TravelMode.Walking,
        _ => TravelMode.Driving
    };

    /// <summary>Google Maps URL travelmode value.</summary>
    public static string ToGoogleUrl(string mode) => mode == "two_wheeler" ? "two-wheeler" : mode;

    public static AssistantAction RouteMap(ParkingLotInfo lot, GeoPoint? origin, string mode, string embedApiKey) =>
        AssistantAction.RouteMap(lot, GoogleMaps.EmbedUrl(origin?.Latitude, origin?.Longitude, lot.Latitude, lot.Longitude, mode, embedApiKey));
}

/// <summary>Answers INFORMATION questions about the route (how long, which way). Never opens Google Maps itself.</summary>
public sealed class GetDirectionsTool(
    IParkingBackendClient backend,
    IDirectionsService directions,
    IOptions<GoogleMapsOptions> maps,
    ILogger<GetDirectionsTool> logger) : AssistantTool
{
    public override string Name => "get_directions";

    public override string Description =>
        "Thông tin đường đi THỜI GIAN THỰC (theo giao thông hiện tại) từ vị trí GPS người dùng tới một bãi: tuyến đường, thời gian, " +
        "quãng đường, cảnh báo kẹt xe, các bước rẽ đầu. Dùng cho câu hỏi thông tin: 'mất bao lâu', 'đi đường nào', 'xa không'. " +
        "KHÔNG dùng khi người dùng ra lệnh đi ngay (khi đó dùng start_navigation). Mỗi lần gọi mất vài giây.";

    public override bool IsEnabled => directions.IsConfigured;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ cần đến.")),
        Optional("travel_mode", Text("Phương tiện. Mặc định 'driving' (ô tô).", TravelModes.Allowed)));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("lot_id") is not { } lotId)
            return ToolResult.Error("MISSING_LOT", "Thiếu lot_id. Hỏi người dùng muốn đến bãi nào.");

        var lot = await backend.GetParkingLotAsync(lotId, ct);
        if (lot is null)
            return ToolResult.Error("LOT_NOT_FOUND", $"Không có bãi đỗ #{lotId}.");

        var mode = TravelModes.Resolve(args.GetString("travel_mode"), context.UserMessage);
        var navigate = AssistantAction.Navigate(lot);
        var map = TravelModes.RouteMap(lot, context.Location, mode, maps.Value.EmbedApiKey);

        if (context.Location is null)
            return new ToolResult
            {
                Success = false,
                ErrorCode = "LOCATION_UNAVAILABLE",
                ErrorMessage = "Chưa có vị trí GPS nên không tính được tuyến đường. Đề nghị bật định vị, hoặc dùng nút chỉ đường trên màn hình (Google Maps tự lấy vị trí).",
                Actions = [navigate, map]
            };

        DirectionsResult result;
        try
        {
            result = await directions.GetDirectionsAsync(context.Location, new GeoPoint(lot.Latitude, lot.Longitude), TravelModes.ToDirections(mode), ct);
        }
        catch (DirectionsUnavailableException ex)
        {
            logger.LogWarning(ex, "Could not get directions to lot {LotId}", lotId);
            return new ToolResult
            {
                Success = false,
                ErrorCode = "DIRECTIONS_UNAVAILABLE",
                ErrorMessage = "Tạm thời không lấy được tuyến đường. Xin lỗi người dùng và mời xem bản đồ / bấm nút chỉ đường trên màn hình.",
                Actions = [navigate, map]
            };
        }

        var best = result.Routes[0];
        return ToolResult.Ok(new
        {
            destination = new { lot_id = lot.Id, lot.Name, lot.Address, AvailableSpots = lot.SpotsUnknown ? (int?)null : lot.AvailableSpots, lot.IsFull },
            travel_mode = mode,
            source = result.Source,
            best_route = new
            {
                via = best.Via is "" ? null : best.Via,   // the Backend ETA names no road; "đi qua <empty>" read badly
                duration = TravelFormat.Duration(best.DurationSeconds),
                distance = TravelFormat.Distance(best.DistanceMeters),
                typical_duration_range = best.TypicalDurationRange,
                notes = best.Notes,
                first_steps = best.Steps.Select(s => $"{s.Instruction} ({s.Distance})").ToList()
            },
            alternative_routes = result.Routes.Skip(1).Select(r => new
            {
                via = r.Via,
                duration = TravelFormat.Duration(r.DurationSeconds),
                distance = TravelFormat.Distance(r.DistanceMeters),
                notes = r.Notes
            }).ToList(),
            other_modes = result.OtherModes.Select(m => new
            {
                travel_mode = m.TravelMode,
                duration = TravelFormat.Duration(m.DurationSeconds)
            }).ToList(),
            // Worded as the reply itself: model v6 sometimes copies this line verbatim.
            ui = "Bản đồ tuyến đường đã hiện trên màn hình. Nếu muốn đi ngay, bạn nói 'dẫn đường' nhé."
        }, [map, navigate]);
    }
}

/// <summary>
/// The user ORDERS to go now ("dẫn đường đi", "mở bản đồ", "đưa tôi tới đó") → the frontend opens Google Maps
/// after reading the reply (phone: the Google Maps app in navigation mode).
/// No GPS needed on the server: Google Maps uses the device location.
/// </summary>
public sealed class StartNavigationTool(IParkingBackendClient backend, IOptions<GoogleMapsOptions> maps) : AssistantTool
{
    public override string Name => "start_navigation";

    public override string Description =>
        "Mở Google Maps để BẮT ĐẦU DẪN ĐƯỜNG tới một bãi. CHỈ gọi khi người dùng ra lệnh đi ngay, ví dụ: 'dẫn đường đi', " +
        "'mở bản đồ', 'đưa tôi tới đó', 'chỉ đường cho tôi đi'. KHÔNG gọi cho câu hỏi thông tin như 'mất bao lâu', 'đi đường nào'. " +
        "Nếu chưa rõ bãi nào, hỏi lại trước.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ cần đến.")),
        Optional("travel_mode", Text("Phương tiện. Mặc định 'driving' (ô tô).", TravelModes.Allowed)));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("lot_id") is not { } lotId)
            return ToolResult.Error("MISSING_LOT", "Thiếu lot_id. Hỏi người dùng muốn được dẫn đường tới bãi nào.");

        var lot = await backend.GetParkingLotAsync(lotId, ct);
        if (lot is null)
            return ToolResult.Error("LOT_NOT_FOUND", $"Không có bãi đỗ #{lotId}.");

        var mode = TravelModes.Resolve(args.GetString("travel_mode"), context.UserMessage);
        return ToolResult.Ok(new
        {
            opening_google_maps = true,
            destination = new { lot_id = lot.Id, lot.Name, AvailableSpots = lot.SpotsUnknown ? (int?)null : lot.AvailableSpots, lot.IsFull, lot.IsOpenNow },
            travel_mode = mode,
            instruction = "Nói MỘT câu ngắn rằng đang mở Google Maps dẫn đường tới bãi này (nếu bãi đầy hoặc đang đóng cửa thì cảnh báo trong cùng câu). " +
                          "Không đọc chi tiết tuyến đường."
        },
        [
            AssistantAction.StartNavigation(lot, TravelModes.ToGoogleUrl(mode)),
            TravelModes.RouteMap(lot, context.Location, mode, maps.Value.EmbedApiKey)
        ]);
    }
}
