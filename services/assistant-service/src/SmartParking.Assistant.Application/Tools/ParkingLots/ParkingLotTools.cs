using SmartParking.Assistant.Application.Knowledge;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>Lot data as sent to the model: money already formatted, no coordinates (the model doesn't need them and must not make them up).</summary>
internal sealed record LotView(
    int LotId,
    string Name,
    string Address,
    double? DistanceKm,
    int? AvailableSpots,
    int? TotalCapacity,
    bool? IsFull,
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
    /// <summary>Only when viewing one lot in detail (lot_id) – multi-lot lists leave it out to keep the prompt short.</summary>
    public object? Floors { get; init; }
    public object? MonthlyPlans { get; init; }
    public string? Rules { get; init; }
    public string? SpotsNote { get; init; }

    public LotView WithDetails(ParkingLotInfo lot) => this with
    {
        Rules = lot.Rules,
        Floors = lot.Floors.Count == 0 ? null
            : lot.Floors.Select(f => new { floor = f.Floor, available_spots = f.AvailableSpots, total_spots = f.TotalSpots }).ToList(),
        MonthlyPlans = lot.MonthlyPlans.Count == 0 ? null
            : lot.MonthlyPlans.Select(p => new
            {
                type = p.Type == "random" ? "chỗ ngẫu nhiên" : "chỗ cố định 24/7",
                price = Money.Format(p.PricePerMonth) + "/tháng",
                remaining = p.Remaining
            }).ToList()
    };

    public static LotView From(ParkingLotInfo lot, double? distanceKm = null)
    {
        var amenities = new List<string>();
        if (lot.HasCoveredRoof) amenities.Add("có mái che");
        if (lot.HasEvCharging) amenities.Add(lot.FreeChargingSlots is { } freeCharging ? $"sạc xe điện, còn {freeCharging} ô sạc trống" : "sạc xe điện");
        if (lot.HasElevator) amenities.Add("gần thang máy");

        return new LotView(
            lot.Id, lot.Name, lot.Address,
            distanceKm is null ? null : Math.Round(distanceKm.Value, 1),
            // unknown count: no capacity / full flag either, or the model presents capacity as free spots
            lot.SpotsUnknown ? null : lot.AvailableSpots, lot.SpotsUnknown ? null : lot.TotalCapacity, lot.SpotsUnknown ? null : lot.IsFull,
            lot.IsOpenNow, lot.OperatingHours,
            lot.PriceNote ?? (lot.HourlyRate == 0 ? "miễn phí" : Money.Format(lot.HourlyRate) + "/giờ"),
            lot.OvernightNote ?? (lot.HourlyRate == 0 ? "miễn phí"
                : lot.OvernightRate > 0 ? Money.Format(lot.OvernightRate) + " (22:00–06:00, khách vãng lai)" : "không mở qua đêm"),
            amenities,
            lot.VehicleTypes.Select(VehicleCategories.Label).ToList(),
            lot.AcceptsCars,
            lot.Area,
            lot.Phone,
            lot.Rating is { } r ? $"{r:0.0}/5 ({lot.ReviewCount} đánh giá trên Google Maps)" : "chưa có đánh giá")
        {
            SpotsNote = lot.SpotsUnknown ? "Chưa lấy được số chỗ trống từ hệ thống – nói rõ với người dùng, KHÔNG nêu số chỗ." : null
        };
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
        "Dùng khi người dùng hỏi bãi gần đây / gần nhất / còn chỗ quanh đây / gợi ý bãi. " +
        "distance_km là đường chim bay: nói \"cách khoảng … km (đường chim bay)\".";

    public override JsonObject? Parameters { get; } = ObjectOf(
    [
        Optional("radius_km", Number("Bán kính tìm (km). Mặc định 5. Chỉ tăng khi người dùng đồng ý mở rộng.")),
        Optional("only_available", Bool("true nếu chỉ lấy bãi đỗ được ô tô ngay: còn chỗ, đang mở cửa, nhận ô tô.")),
        Optional("require_ev_charging", Bool("true nếu người dùng cần sạc xe điện.")),
        Optional("require_covered", Bool("true nếu người dùng cần bãi có mái che / trong nhà.")),
        Optional("min_available_spots", Integer("Số chỗ trống tối thiểu người dùng yêu cầu.")),
        Optional("max_hourly_rate", Number("Giá mỗi giờ tối đa (VND), ví dụ 20000.")),
        .. LotQuery.ExtendedSchema(options.Value.ExtendedTools)
    ]);

    /// <summary>Searches nearby lots and offers the system's few lots when none are within the radius.</summary>
    /// <param name="args">The search radius, filters, and sort options.</param>
    /// <param name="context">The user's location and request context.</param>
    /// <param name="ct">The token that cancels backend requests.</param>
    /// <returns>The matching lots, counts within the radius, and navigation actions, or a location error.</returns>
    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (context.Location is null)
            return ToolResult.Error("LOCATION_UNAVAILABLE",
                "Chưa có vị trí của người dùng. Đề nghị họ bật định vị trên thiết bị, hoặc hỏi khu vực/địa chỉ rồi dùng get_parking_lots với area_keyword.");

        var radius = Math.Clamp(args.GetDouble("radius_km") ?? _options.DefaultSearchRadiusKm, 0.5, _options.MaxSearchRadiusKm);
        var nearby = await backend.SearchNearbyLotsAsync(context.Location, radius, ct);
        var onlyLots = nearby.Count == 0 ? await FewLots.AllWhenNoneNearAsync(backend, context.Location, ct) : null;
        if (onlyLots is not null) nearby = onlyLots;

        var filtered = LotQuery.Filter(nearby, n => n.Lot, args).ToList();
        var sorted = LotQuery.Sort(filtered, n => n.Lot, n => n.DistanceKm, args)?.ToList() ?? filtered;   // default: nearest first
        var matches = sorted.Take(MaxResults).ToList();

        var data = new
        {
            radius_km = radius,
            total_lots_in_radius = onlyLots is null ? nearby.Count : 0,
            bookable_for_cars_in_radius = onlyLots is null ? nearby.Count(n => n.Lot.IsBookableForCars) : 0,
            excluded_by_user_filters = nearby.Count - filtered.Count,
            more_results_not_shown = filtered.Count - matches.Count,
            lots = matches.Select(n => LotView.From(n.Lot, n.DistanceKm)).ToList(),
            note = onlyLots is not null ? $"Không có bãi nào trong bán kính {radius} km. {FewLots.OnlyLotsNote}"
                : nearby.Count == 0 ? $"Không có bãi nào trong bán kính {radius} km. Thông báo và đề nghị mở rộng bán kính."
                : null
        };

        var actions = matches.Select(n => AssistantAction.Navigate(n.Lot)).ToList();
        return ToolResult.Ok(data, actions);
    }
}

public sealed class GetParkingLotsTool(IParkingBackendClient backend, IOptions<AssistantOptions> options) : AssistantTool
{
    public override string Name => "get_parking_lots";

    private const int MaxResults = 10;

    public override string Description =>
        "Tra cứu bãi đỗ trong hệ thống theo ID hoặc theo khu vực/tên địa điểm (thành phố, quận, đường, toà nhà, trường học). " +
        "Hệ thống có bãi ở TP.HCM, Hà Nội (Hòa Lạc), Đà Nẵng, Cần Thơ, Quy Nhơn. Dùng khi chưa có GPS hoặc người dùng nêu địa điểm. " +
        "Chỉ có distance_km khi biết vị trí người dùng; không có thì KHÔNG được nêu khoảng cách. " +
        "distance_km là đường chim bay: nói \"cách khoảng … km (đường chim bay)\"; quãng đường lái xe phải lấy từ get_directions.";

    public override JsonObject? Parameters { get; } = ObjectOf(
    [
        Optional("lot_id", Integer("ID bãi cần xem chi tiết.")),
        Optional("area_keyword", Text("Từ khoá khu vực/tên, ví dụ 'Quận 1', 'Thủ Đức', 'Đà Nẵng', 'FPT', 'Landmark'.")),
        Optional("only_available", Bool("true nếu chỉ lấy bãi đỗ được ô tô ngay: còn chỗ, đang mở cửa, nhận ô tô.")),
        .. options.Value.ExtendedTools
            ?
            [
                Optional("require_ev_charging", Bool("true nếu người dùng cần sạc xe điện.")),
                Optional("require_covered", Bool("true nếu người dùng cần bãi có mái che / trong nhà.")),
                Optional("max_hourly_rate", Number("Giá mỗi giờ tối đa (VND), ví dụ 20000."))
            ]
            : Array.Empty<SchemaProperty>(),
        .. LotQuery.ExtendedSchema(options.Value.ExtendedTools)
    ]);

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var keyword = args.GetString("area_keyword");
        // Users ask about places they are not at: distances run from the place they named, GPS only when they named none.
        var place = keyword is null ? null : Landmarks.Find(keyword);
        var origin = place?.Point ?? context.Location;
        double? Distance(ParkingLotInfo l) =>
            origin is { } o ? GeoMath.DistanceKm(o.Latitude, o.Longitude, l.Latitude, l.Longitude) : null;
        var distanceNote = place is not null
            ? $"distance_km tính từ {place.Name}, KHÔNG phải từ vị trí người dùng – nói rõ \"cách {place.Name} … km\"."
            : context.Location is null ? "Không có vị trí người dùng nên KHÔNG có khoảng cách – không được nêu khoảng cách." : null;

        if (args.GetInt("lot_id") is { } lotId)
        {
            var lot = await backend.GetParkingLotAsync(lotId, ct);
            return lot is null
                ? ToolResult.Error("LOT_NOT_FOUND", $"Không có bãi đỗ #{lotId}.")
                : ToolResult.Ok(new { lots = new[] { LotView.From(lot, Distance(lot)).WithDetails(lot) }, distance_note = distanceNote },
                    [AssistantAction.Navigate(lot)]);
        }

        var lots = await backend.GetParkingLotsAsync(ct);
        IEnumerable<ParkingLotInfo> query = lots;

        if (keyword is not null)
        {
            // "ký túc xá" ↔ "KTX": compare both sides in abbreviated form.
            var folded = TextSearch.Abbreviate(TextSearch.Fold(keyword));
            string Key(string? text) => TextSearch.Abbreviate(TextSearch.Fold(text));

            // "Bãi đỗ Saigon Centre" is that place's own lot; "Bãi giữ xe gần BV Chợ Rẫy" only sits near it.
            bool IsPlacesOwnLot(ParkingLotInfo l)
            {
                var name = Key(l.Name);
                var at = name.IndexOf(folded, StringComparison.Ordinal);
                return at >= 0 && !TextSearch.ContainsTerm(name[..at], "gan", wholeWord: true);
            }

            // "gần bệnh viện Chợ Rẫy" = lots around that place, not just the one lot whose name says so.
            // Kept as a lot/area search when it names a district/city ("Thủ Đức" is also a landmark), a whole lot name,
            // or a place with its own lot ("Saigon Centre").
            if (place is not null
                && !lots.Any(l => TextSearch.ContainsTerm(Key(l.Area), folded))
                && !lots.Any(l => TextSearch.ContainsTerm(folded, Key(l.Name)))
                && !lots.Any(IsPlacesOwnLot))
                return await NearLandmarkAsync(place, args, ct);

            // A one- or two-letter keyword ("A" for "Bãi xe nhiều tầng A") is a substring of nearly every lot: whole word only
            var matched = lots.Where(l => TextSearch.ContainsTerm(TextSearch.Abbreviate(TextSearch.Fold($"{l.Name} {l.Address} {l.Area}")), folded,
                wholeWord: folded.Length < 3)).ToList();
            if (matched.Count == 0)   // "bãi ô tô 24/24" → "Bãi giữ xe ô tô 24/24": match by distinctive words
                matched = lots.Where(l => LotNameMatcher.MatchesKeyword(l, keyword)).ToList();
            if (matched.Count == 0 && place is not null)   // a district/city-named landmark no lot area mentions
                return await NearLandmarkAsync(place, args, ct);
            if (matched.Count == 0)
            {
                // Don't hand hundreds of lots to the model – only suggest the areas that exist.
                var areas = lots.Select(l => l.Area).OfType<string>().Distinct().Order().ToList();
                var few = FewLots.Hint(lots);
                return ToolResult.Ok(new
                {
                    total = 0,
                    // A sentence users can read: the fine-tuned model often reads the note verbatim to the user.
                    note = few is null
                        ? $"Mình chưa biết '{keyword}' ở đâu. Bạn bật định vị để mình tìm bãi gần bạn, hoặc cho mình biết quận/thành phố nhé."
                        : $"Mình chưa biết '{keyword}' ở đâu. {few}",
                    available_areas = few is null ? areas : null
                });
            }
            query = matched;
        }

        query = LotQuery.Filter(query, l => l, args);

        // Default: lots that can take a car first; then nearest (with GPS) or best rated.
        var ordered = query.OrderByDescending(l => l.IsBookableForCars);
        var result = (LotQuery.Sort(query, l => l, Distance, args)
                      ?? (context.Location is not null ? ordered.ThenBy(l => Distance(l)) : ordered.ThenByDescending(l => l.Rating ?? 0))).ToList();
        var shown = result.Take(MaxResults).ToList();
        return ToolResult.Ok(
            new
            {
                total = result.Count,
                more_results_not_shown = result.Count - shown.Count,
                // A name search returning exactly 1 lot = the user asks about that lot → include floors and monthly plans as for lot_id.
                lots = shown.Select(l => shown.Count == 1 ? LotView.From(l, Distance(l)).WithDetails(l) : LotView.From(l, Distance(l))).ToList(),
                distance_note = distanceNote,
                note = result.Count > MaxResults ? "Danh sách dài – nếu cần, hỏi người dùng khu vực cụ thể hơn." : null
            },
            shown.Select(AssistantAction.Navigate).ToList());
    }

    private async Task<ToolResult> NearLandmarkAsync(Landmarks.Landmark place, ToolArguments args, CancellationToken ct)
    {
        var radius = options.Value.DefaultSearchRadiusKm;
        var nearby = await backend.SearchNearbyLotsAsync(place.Point, radius, ct);
        var onlyLots = nearby.Count == 0 ? await FewLots.AllWhenNoneNearAsync(backend, place.Point, ct) : null;
        if (onlyLots is not null) nearby = onlyLots;
        var filtered = LotQuery.Filter(nearby, n => n.Lot, args).ToList();
        var shown = (LotQuery.Sort(filtered, n => n.Lot, n => n.DistanceKm, args)?.ToList() ?? filtered).Take(MaxResults).ToList();   // default: nearest first
        return ToolResult.Ok(
            new
            {
                landmark = place.Name,
                total = filtered.Count,
                more_results_not_shown = filtered.Count - shown.Count,
                lots = shown.Select(n => LotView.From(n.Lot, n.DistanceKm)).ToList(),
                distance_note = $"distance_km tính từ {place.Name}, KHÔNG phải từ vị trí người dùng – nói rõ \"cách {place.Name} … km\".",
                note = onlyLots is not null ? $"Không có bãi nào trong bán kính {radius} km quanh {place.Name}. {FewLots.OnlyLotsNote}"
                    : nearby.Count == 0 ? $"Không có bãi nào trong bán kính {radius} km quanh {place.Name}."
                    : null
            },
            shown.Select(n => AssistantAction.Navigate(n.Lot)).ToList());
    }
}

/// <summary>
/// With only a handful of lots (the real Backend has one today), name them: listing "areas with lots" or suggesting a
/// wider radius reads like an error when the answer is simply "we only have these". Live test 20/10/2026: the model
/// dropped a hint sentence and still offered a wider radius, so a search with nothing in range returns those lots instead.
/// </summary>
internal static class FewLots
{
    private const int Max = 3;
    private const double AnyDistanceKm = 20_000;   // half the Earth's circumference: every lot

    public const string OnlyLotsNote = "Đây là (các) bãi hệ thống đang có, kèm khoảng cách – nói rõ là ở xa, KHÔNG đề nghị mở rộng bán kính.";

    public static string? Hint(IReadOnlyList<ParkingLotInfo> lots) => lots.Count is > 0 and <= Max
        ? $"Hiện hệ thống mới có {string.Join(", ", lots.Select(l => l.Area is null ? l.Name : $"{l.Name} ({l.Area})"))}."
        : null;

    /// <summary>Nothing within the radius: every lot with its distance when only a few exist, null when there are many.</summary>
    public static async Task<IReadOnlyList<NearbyLot>?> AllWhenNoneNearAsync(IParkingBackendClient backend, GeoPoint point, CancellationToken ct) =>
        (await backend.GetParkingLotsAsync(ct)).Count is > 0 and <= Max ? await backend.SearchNearbyLotsAsync(point, AnyDistanceKm, ct) : null;
}

public sealed class EstimateParkingFeeTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "estimate_parking_fee";

    public override string Description =>
        "Ước tính phí gửi xe tại một bãi cho một khoảng thời gian, cùng cách tính với lúc thu phí khi xe ra (cả lượt gửi không quá " +
        "thời gian miễn phí thì 0đ; cộng phí qua đêm cho mỗi khung đêm lượt gửi chạm vào, áp dụng cho mọi khách). " +
        "Người dùng nói giờ bắt đầu thì truyền start_time. LUÔN dùng tool này khi cần con số tiền, không tự nhẩm.";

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

public sealed class GetParkingPoliciesTool(IParkingBackendClient backend, IPolicyRetriever retriever) : AssistantTool
{
    private static readonly string[] Topics =
        ["reservation", "cancellation", "pricing", "grace_period", "overnight", "payment", "monthly_fee", "security", "privacy"];

    public override string Name => "get_parking_policies";

    public override string Description =>
        "Tra cứu quy định/chính sách chính thức: giữ chỗ, huỷ & hoàn tiền, cách tính phí, thời gian miễn phí, phí qua đêm," +
        "phương thức thanh toán & nợ chưa trả, vé tháng (monthly_fee), an ninh/nhận diện biển số, bảo vệ dữ liệu cá nhân.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("topic", Text("Chủ đề cần tra. Bỏ trống để lấy tất cả.", Topics)));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var topic = args.GetString("topic");
        if (retriever.HasCorpus)
        {
            var today = DateOnly.FromDateTime(context.Now.ToOffset(TimeSpan.FromHours(7)).DateTime);
            var hits = retriever.Search(topic, context.UserMessage, today);
            if (hits.Count == 0)
                return ToolResult.Error("POLICY_NOT_FOUND", "Mình chưa có thông tin chính sách cho câu hỏi này. Bạn có thể liên hệ nhân viên hỗ trợ để được trả lời chính xác.", "escalate_to_human");
            return ToolResult.Ok(new
            {
                policies = hits.Select(h => new PolicyInfo(h.Topic, h.DocTitle + " – " + h.Section, h.Content)).ToList(),
                effective_from = hits.Max(h => h.EffectiveFrom).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture)
            });
        }
        var policies = await backend.GetPoliciesAsync(ct);
        var selected = topic is null ? policies : policies.Where(p => p.Topic == topic).ToList();
        if (selected.Count == 0) selected = policies;

        return ToolResult.Ok(new { policies = selected });
    }
}
