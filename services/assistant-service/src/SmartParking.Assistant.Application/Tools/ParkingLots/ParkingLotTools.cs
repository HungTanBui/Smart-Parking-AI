using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>Dạng dữ liệu bãi đỗ gửi cho model: đã format tiền, không có toạ độ (model không cần và không được bịa).</summary>
internal sealed record LotView(
    int LotId,
    string Name,
    string Address,
    double? DistanceKm,
    int AvailableSpots,
    int TotalCapacity,
    bool IsFull,
    bool IsOpenNow,
    string OperatingHours,
    string HourlyRate,
    string OvernightRate,
    IReadOnlyList<string> Amenities,
    IReadOnlyList<string> VehicleTypes,
    bool AcceptsCars,
    string? Area,
    string? Phone,
    string? Rating)
{
    public static LotView From(ParkingLotInfo lot, double? distanceKm = null)
    {
        var amenities = new List<string>();
        if (lot.HasCoveredRoof) amenities.Add("có mái che");
        if (lot.HasEvCharging) amenities.Add("sạc xe điện");
        if (lot.HasElevator) amenities.Add("gần thang máy");

        return new LotView(
            lot.Id, lot.Name, lot.Address,
            distanceKm is null ? null : Math.Round(distanceKm.Value, 1),
            lot.AvailableSpots, lot.TotalCapacity, lot.IsFull, lot.IsOpenNow, lot.OperatingHours,
            lot.HourlyRate == 0 ? "miễn phí" : Money.Format(lot.HourlyRate) + "/giờ",
            lot.HourlyRate == 0 ? "miễn phí"
                : lot.OvernightRate > 0 ? Money.Format(lot.OvernightRate) + " (22:00–06:00, khách vãng lai)" : "không mở qua đêm",
            amenities,
            lot.VehicleTypes.Select(VehicleCategories.Label).ToList(),
            lot.AcceptsCars,
            lot.Area,
            lot.Phone,
            lot.Rating is { } r ? $"{r:0.0}/5 ({lot.ReviewCount} đánh giá trên Google Maps)" : "chưa có đánh giá");
    }
}

public sealed class SearchNearbyParkingLotsTool(IParkingBackendClient backend, IOptions<AssistantOptions> options) : AssistantTool
{
    private const int MaxResults = 5;
    private readonly AssistantOptions _options = options.Value;

    public override string Name => "search_nearby_parking_lots";

    public override string Description =>
        "Tìm bãi đỗ quanh vị trí GPS hiện tại của người dùng (vị trí lấy tự động từ thiết bị, KHÔNG hỏi toạ độ). " +
        "Kết quả sắp theo khoảng cách, có số chỗ trống thời gian thực, giá giờ, giá qua đêm, tiện ích. " +
        "Dùng khi người dùng hỏi bãi gần đây / gần nhất / còn chỗ quanh đây / gợi ý bãi.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("radius_km", Number("Bán kính tìm (km). Mặc định 5. Chỉ tăng khi người dùng đồng ý mở rộng.")),
        Optional("only_available", Bool("true nếu chỉ lấy bãi đỗ được ô tô ngay: còn chỗ, đang mở cửa, nhận ô tô.")),
        Optional("require_ev_charging", Bool("true nếu người dùng cần sạc xe điện.")),
        Optional("require_covered", Bool("true nếu người dùng cần bãi có mái che / trong nhà.")),
        Optional("min_available_spots", Integer("Số chỗ trống tối thiểu người dùng yêu cầu.")),
        Optional("max_hourly_rate", Number("Giá mỗi giờ tối đa (VND), ví dụ 20000.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (context.Location is null)
            return ToolResult.Error("LOCATION_UNAVAILABLE",
                "Chưa có vị trí của người dùng. Đề nghị họ bật định vị trên thiết bị, hoặc hỏi khu vực/địa chỉ rồi dùng get_parking_lots với area_keyword.");

        var radius = Math.Clamp(args.GetDouble("radius_km") ?? _options.DefaultSearchRadiusKm, 0.5, _options.MaxSearchRadiusKm);
        var nearby = await backend.SearchNearbyLotsAsync(context.Location, radius, ct);

        var onlyAvailable = args.GetBool("only_available") == true;
        var needEv = args.GetBool("require_ev_charging") == true;
        var needCovered = args.GetBool("require_covered") == true;
        var minSpots = args.GetInt("min_available_spots");
        var maxRate = args.GetDouble("max_hourly_rate");

        var filtered = nearby.Where(n =>
                (!onlyAvailable || n.Lot.IsBookableForCars)
                && (!needEv || n.Lot.HasEvCharging)
                && (!needCovered || n.Lot.HasCoveredRoof)
                && (minSpots is null || n.Lot.AvailableSpots >= minSpots)
                && (maxRate is null || n.Lot.HourlyRate <= (decimal)maxRate.Value))
            .ToList();
        var matches = filtered.Take(MaxResults).ToList();

        var data = new
        {
            radius_km = radius,
            total_lots_in_radius = nearby.Count,
            bookable_for_cars_in_radius = nearby.Count(n => n.Lot.IsBookableForCars),
            excluded_by_user_filters = nearby.Count - filtered.Count,
            more_results_not_shown = filtered.Count - matches.Count,
            lots = matches.Select(n => LotView.From(n.Lot, n.DistanceKm)).ToList(),
            note = nearby.Count == 0
                ? $"Không có bãi nào trong bán kính {radius} km. Thông báo và đề nghị mở rộng bán kính."
                : null
        };

        var actions = matches.Where(n => n.Lot.IsBookableForCars).Select(n => AssistantAction.Navigate(n.Lot)).ToList();
        return ToolResult.Ok(data, actions);
    }
}

public sealed class GetParkingLotsTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "get_parking_lots";

    private const int MaxResults = 10;

    public override string Description =>
        "Tra cứu bãi đỗ trong hệ thống theo ID hoặc theo khu vực/tên địa điểm (thành phố, quận, đường, toà nhà, trường học). " +
        "Hệ thống có bãi ở TP.HCM, Hà Nội (Hòa Lạc), Đà Nẵng, Cần Thơ, Quy Nhơn. Dùng khi chưa có GPS hoặc người dùng nêu địa điểm. " +
        "Chỉ có distance_km khi biết vị trí người dùng; không có thì KHÔNG được nêu khoảng cách.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("lot_id", Integer("ID bãi cần xem chi tiết.")),
        Optional("area_keyword", Text("Từ khoá khu vực/tên, ví dụ 'Quận 1', 'Thủ Đức', 'Đà Nẵng', 'FPT', 'Landmark'.")),
        Optional("only_available", Bool("true nếu chỉ lấy bãi đỗ được ô tô ngay: còn chỗ, đang mở cửa, nhận ô tô.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        // Có GPS → kèm khoảng cách THẬT; không có → để trống và nói rõ cho model (tránh model tự bịa "cách X km").
        double? Distance(ParkingLotInfo l) =>
            context.Location is { } me ? GeoMath.DistanceKm(me.Latitude, me.Longitude, l.Latitude, l.Longitude) : null;
        var distanceNote = context.Location is null ? "Không có vị trí người dùng nên KHÔNG có khoảng cách – không được nêu khoảng cách." : null;

        if (args.GetInt("lot_id") is { } lotId)
        {
            var lot = await backend.GetParkingLotAsync(lotId, ct);
            return lot is null
                ? ToolResult.Error("LOT_NOT_FOUND", $"Không có bãi đỗ #{lotId}.")
                : ToolResult.Ok(new { lots = new[] { LotView.From(lot, Distance(lot)) }, distance_note = distanceNote },
                    lot.IsBookableForCars ? [AssistantAction.Navigate(lot)] : []);
        }

        var lots = await backend.GetParkingLotsAsync(ct);
        var keyword = args.GetString("area_keyword");
        IEnumerable<ParkingLotInfo> query = lots;

        if (keyword is not null)
        {
            var folded = TextSearch.Fold(keyword);
            var matched = lots.Where(l => TextSearch.Fold($"{l.Name} {l.Address} {l.Area}").Contains(folded)).ToList();
            if (matched.Count == 0)
            {
                // Không trả cả trăm bãi cho model – chỉ gợi ý các khu vực đang có.
                var areas = lots.Select(l => l.Area).OfType<string>().Distinct().Order().ToList();
                return ToolResult.Ok(new
                {
                    total = 0,
                    note = $"Không có bãi nào khớp '{keyword}'. Hỏi lại người dùng hoặc chọn một khu vực đang có.",
                    available_areas = areas
                });
            }
            query = matched;
        }

        if (args.GetBool("only_available") == true)
            query = query.Where(l => l.IsBookableForCars);

        // Ưu tiên bãi đặt được cho ô tô; rồi gần nhất (nếu có GPS) hoặc đánh giá cao.
        var ordered = query.OrderByDescending(l => l.IsBookableForCars);
        var result = (context.Location is not null
            ? ordered.ThenBy(l => Distance(l))
            : ordered.ThenByDescending(l => l.Rating ?? 0)).ToList();
        var shown = result.Take(MaxResults).ToList();
        return ToolResult.Ok(
            new
            {
                total = result.Count,
                more_results_not_shown = result.Count - shown.Count,
                lots = shown.Select(l => LotView.From(l, Distance(l))).ToList(),
                distance_note = distanceNote,
                note = result.Count > MaxResults ? "Danh sách dài – nếu cần, hỏi người dùng khu vực cụ thể hơn." : null
            },
            shown.Where(l => l.IsBookableForCars).Take(5).Select(AssistantAction.Navigate).ToList());
    }
}

public sealed class EstimateParkingFeeTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "estimate_parking_fee";

    public override string Description =>
        "Ước tính phí gửi xe tại một bãi cho một khoảng thời gian (Backend tính theo block 15 phút, miễn phí 15 phút/ngày, " +
        "phí qua đêm với khách vãng lai). LUÔN dùng tool này khi cần con số tiền, không tự nhẩm.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ.")),
        Required("duration_minutes", Integer("Thời lượng gửi xe, tính bằng phút (ví dụ 3 tiếng = 180).")),
        Optional("start_time", Text("Thời điểm bắt đầu, ISO 8601 giờ Việt Nam, ví dụ 2026-09-30T18:00. Bỏ trống = bây giờ.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("lot_id") is not { } lotId)
            return ToolResult.Error("MISSING_LOT", "Thiếu lot_id. Hãy hỏi người dùng muốn gửi ở bãi nào.");
        if (args.GetInt("duration_minutes") is not { } minutes || minutes <= 0)
            return ToolResult.Error("MISSING_DURATION", "Thiếu thời lượng gửi xe. Hãy hỏi người dùng định gửi bao lâu.");

        var start = args.GetDateTime("start_time") ?? context.Now;
        var result = await backend.EstimateFeeAsync(lotId, start, minutes, isGuest: !context.IsAuthenticated, ct);
        if (!result.Success)
            return ToolResult.Error(result.ErrorCode!, result.ErrorMessage!);

        var quote = result.Value!;
        return ToolResult.Ok(new
        {
            lot_id = quote.LotId,
            lot_name = quote.LotName,
            start_time = VietnamTime.Format(start),
            duration_minutes = quote.DurationMinutes,
            estimated_amount = Money.Format(quote.Amount),
            customer_type = context.IsAuthenticated ? "khách đăng ký" : "khách vãng lai",
            breakdown = quote.Breakdown
        });
    }
}

public sealed class GetParkingPoliciesTool(IParkingBackendClient backend) : AssistantTool
{
    private static readonly string[] Topics =
        ["reservation", "cancellation", "pricing", "grace_period", "overnight", "payment", "monthly_fee", "security", "privacy"];

    public override string Name => "get_parking_policies";

    public override string Description =>
        "Tra cứu quy định/chính sách chính thức: giữ chỗ, huỷ & hoàn tiền, cách tính phí, miễn phí 15 phút, phí qua đêm, " +
        "phương thức thanh toán, phí tháng, an ninh/nhận diện biển số, bảo vệ dữ liệu cá nhân.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("topic", Text("Chủ đề cần tra. Bỏ trống để lấy tất cả.", Topics)));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var policies = await backend.GetPoliciesAsync(ct);
        var topic = args.GetString("topic");
        var selected = topic is null ? policies : policies.Where(p => p.Topic == topic).ToList();
        if (selected.Count == 0) selected = policies;

        return ToolResult.Ok(new { policies = selected });
    }
}
