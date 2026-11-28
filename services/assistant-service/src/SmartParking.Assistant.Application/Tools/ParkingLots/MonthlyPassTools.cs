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
        if (args.GetInt("months") is not { } months || months <= 0)
            return ToolResult.Error("MISSING_MONTHS", "bạn muốn gửi mấy tháng?", "Hỏi người dùng số tháng.");
        if (months > MaxMonths)
            return ToolResult.Error(TooManyMonths,
                $"vé tháng chỉ bán tối đa {MaxMonths} tháng mỗi lần. Bạn mua {MaxMonths} tháng trước rồi gia hạn thêm {months - MaxMonths} tháng khi gần hết hạn nhé.",
                $"Báo giới hạn {MaxMonths} tháng; có thể gọi lại tool với months={MaxMonths} để báo giá.");
        var plan = PlanType(args.GetString("plan_type")) ?? PlanType(context.UserMessage);
        if (plan is null)
            return ToolResult.Error(PlanTypeNeeded,
                "bạn muốn vé tháng chỗ cố định (luôn có ô riêng) hay chỗ ngẫu nhiên (đỗ ô trống bất kỳ, giá rẻ hơn)?",
                "Hỏi người dùng chọn Fixed hay Random rồi gọi lại tool với plan_type.");

        var start = args.GetDateTime("start_date") is { } d ? DateOnly.FromDateTime(d.DateTime) : DateOnly.FromDateTime(context.Now.ToVietnam().DateTime);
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

    /// <summary>"Fixed" / "Random" from the argument or the user's words ("cố định", "ngẫu nhiên"); null when not said.</summary>
    internal static string? PlanType(string? text) => TextSearch.Fold(text) switch
    {
        var t when t.Contains("fixed") || t.Contains("co dinh") || t.Contains("rieng") => "Fixed",
        var t when t.Contains("random") || t.Contains("ngau nhien") || t.Contains("bat ky") => "Random",
        _ => null
    };
}
