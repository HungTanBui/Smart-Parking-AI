using System.Text.Json.Nodes;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Price of a monthly pass from Booking (subscriptions/quote, 1–12 months, total = monthly fee × months). Plan 27/11 GĐ 4:
/// "gửi 6 tháng" must be a monthly pass, never an hourly booking multiplied by the model.
/// </summary>
public sealed class GetMonthlyPassQuoteTool(IParkingBackendClient backend) : AssistantTool
{
    public const int MaxMonths = 12;
    public const string PlanTypeNeeded = "PLAN_TYPE_NEEDED";
    public const string TooManyMonths = "TOO_MANY_MONTHS";

    public override string Name => "get_monthly_pass_quote";

    public override string Description =>
        "Báo giá vé tháng của một bãi: phí mỗi tháng và tổng tiền cho số tháng người dùng nói (1–12 tháng). " +
        "Dùng khi người dùng hỏi gửi theo tháng / vé tháng / nửa năm / 1 năm – KHÔNG dùng estimate_parking_fee hay prepare_reservation cho việc này.";

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ.")),
        Required("months", Integer("Số tháng, 1–12.")),
        Optional("plan_type", Text("\"Fixed\" (chỗ cố định riêng) hoặc \"Random\" (đỗ chỗ trống bất kỳ). Bỏ trống nếu người dùng chưa chọn.")),
        Optional("start_date", Text("Ngày bắt đầu, yyyy-MM-dd. Bỏ trống = hôm nay.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("lot_id") is not { } lotId)
            return ToolResult.Error("MISSING_LOT", "bạn muốn mua vé tháng ở bãi nào?", "Hỏi người dùng tên bãi.");
        var (months, plan, start, error) = Read(args, context);
        if (error is not null) return error;

        var result = await backend.GetMonthlyPassQuoteAsync(lotId, plan, start, months, ct);
        if (!result.Success) return ToolResult.Error(result.ErrorCode!, result.ErrorMessage!);

        var q = result.Value!;
        return ToolResult.Ok(new
        {
            lot_id = q.LotId,
            lot_name = q.LotName,
            plan_type = q.PlanType == "Fixed" ? "chỗ cố định" : "chỗ ngẫu nhiên",
            months = q.Months,
            start_date = $"{q.StartDate:dd/MM/yyyy}",
            end_date = $"{q.EndDate:dd/MM/yyyy}",
            monthly_fee = Money.Format(q.MonthlyFee),
            total_amount = Money.Format(q.TotalAmount),
            breakdown = $"{q.Months} tháng × {Money.Format(q.MonthlyFee)} = {Money.Format(q.TotalAmount)}",
            random_quota_left = q.RandomQuota
        });
    }

    /// <summary>Months, plan and start shared with <see cref="PrepareMonthlyPassTool"/>; an error when one is missing or out of range.</summary>
    internal static (int Months, string Plan, DateOnly Start, ToolResult? Error) Read(ToolArguments args, ToolContext context)
    {
        var start = args.GetDateTime("start_date") is { } d ? DateOnly.FromDateTime(d.DateTime) : DateOnly.FromDateTime(context.Now.ToVietnam().DateTime);
        if (args.GetInt("months") is not { } months || months <= 0)
            return (0, "", start, ToolResult.Error("MISSING_MONTHS", "bạn muốn gửi mấy tháng?", "Hỏi người dùng số tháng."));
        if (months > MaxMonths)
            return (0, "", start, ToolResult.Error(TooManyMonths,
                $"vé tháng chỉ bán tối đa {MaxMonths} tháng mỗi lần. Bạn mua {MaxMonths} tháng trước rồi gia hạn thêm {months - MaxMonths} tháng khi gần hết hạn nhé.",
                $"Báo giới hạn {MaxMonths} tháng; có thể gọi lại tool với months={MaxMonths}."));
        if ((PlanType(args.GetString("plan_type")) ?? PlanType(context.UserMessage)) is not { } plan)
            return (0, "", start, ToolResult.Error(PlanTypeNeeded,
                "bạn muốn vé tháng chỗ cố định (luôn có ô riêng) hay chỗ ngẫu nhiên (đỗ ô trống bất kỳ, giá rẻ hơn)?",
                "Hỏi người dùng chọn Fixed hay Random rồi gọi lại tool với plan_type."));
        return (months, plan, start, null);
    }

    /// <summary>"Fixed" / "Random" from the argument or the user's words ("cố định", "ngẫu nhiên"); null when not said.</summary>
    internal static string? PlanType(string? text) => TextSearch.Fold(text) switch
    {
        var t when t.Contains("fixed") || t.Contains("co dinh") || t.Contains("rieng") => "Fixed",
        var t when t.Contains("random") || t.Contains("ngau nhien") || t.Contains("bat ky") => "Random",
        _ => null
    };
}

/// <summary>
/// DRAFT of a monthly pass registration (plan 27/11 GĐ 4): priced by Booking's quote, created only when the user taps Confirm.
/// The plate must be one of the user's registered cars; with one car it is used, with several the user is asked.
/// </summary>
public sealed class PrepareMonthlyPassTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "prepare_monthly_pass";

    public override string Description =>
        "Soạn BẢN NHÁP đăng ký vé tháng (chưa đăng ký thật): bãi, số tháng, gói cố định/ngẫu nhiên, xe. Người dùng phải bấm 'Xác nhận' " +
        "thì mới đăng ký. Dùng sau khi đã báo giá bằng get_monthly_pass_quote và người dùng muốn mua.";

    public override bool RequiresAuthentication => true;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ.")),
        Required("months", Integer("Số tháng, 1–12.")),
        Optional("plan_type", Text("\"Fixed\" hoặc \"Random\".")),
        Optional("plate_number", Text("Biển số xe người dùng nói; bỏ trống thì máy chủ dùng xe đã đăng ký.")),
        Optional("start_date", Text("Ngày bắt đầu, yyyy-MM-dd. Bỏ trống = hôm nay.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("lot_id") is not { } lotId)
            return ToolResult.Error("MISSING_LOT", "bạn muốn đăng ký vé tháng ở bãi nào?", "Hỏi người dùng tên bãi.");
        var (months, plan, start, error) = GetMonthlyPassQuoteTool.Read(args, context);
        if (error is not null) return error;

        var userId = context.RequireUserId();
        var vehicles = await backend.GetUserVehiclesAsync(userId, ct);
        var typed = args.GetString("plate_number");
        var vehicle = typed is not null
            ? vehicles.FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, typed))
            : vehicles.Count == 1 ? vehicles[0] : null;
        if (vehicle is null)
            return ToolResult.Error("VEHICLE_CHOICE_NEEDED", vehicles.Count == 0
                    ? "bạn chưa có xe nào đã đăng ký. Bạn thêm xe ở mục \"Xe của tôi\" rồi mình đăng ký vé tháng giúp nhé."
                    : $"bạn muốn đăng ký vé tháng cho xe nào: {string.Join(" hay ", vehicles.Select(v => v.PlateNumber))}?",
                "Hỏi người dùng chọn một xe đã đăng ký, rồi gọi lại với plate_number đó.");

        var quote = await backend.GetMonthlyPassQuoteAsync(lotId, plan, start, months, ct);
        if (!quote.Success) return ToolResult.Error(quote.ErrorCode!, quote.ErrorMessage!);
        var q = quote.Value!;

        var summary = $"Đăng ký vé tháng tại {q.LotName} ({(plan == "Fixed" ? "chỗ cố định" : "chỗ ngẫu nhiên")}) cho xe {vehicle.PlateNumber}, " +
                      $"{months} tháng từ {q.StartDate:dd/MM/yyyy} đến {q.EndDate:dd/MM/yyyy}: {months} × {Money.Format(q.MonthlyFee)} = " +
                      $"{Money.Format(q.TotalAmount)}. Sau khi xác nhận, đăng ký được giữ 15 phút chờ thanh toán.";
        var pending = new PendingAction(PendingAction.NewId(), PendingActionKind.CreateMonthlyPass, userId, summary,
            context.Now.Add(context.PendingActionTtl), MonthlyPass: new MonthlyPassRequest(lotId, plan, vehicle.PlateNumber, start, months));
        return ToolResult.AwaitingConfirmation(pending, new
        {
            draft_summary = summary,
            instruction = "CHƯA đăng ký. Tóm tắt bản nháp và nhắc người dùng bấm 'Xác nhận' trên màn hình. Không được nói đã đăng ký thành công."
        });
    }
}
