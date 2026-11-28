using System.Text.Json;
using System.Text.Json.Nodes;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.Account;

/// <summary>
/// Read-only tools over the driver's own Backend data (plan 27/11 GĐ 8, Khôi chose drivers/guests only). Each tool reads one fixed
/// Gateway path with the user's own token; only the fields a driver needs reach the model. Money/wallet movements, PIN, password and
/// identity endpoints are deliberately not exposed.
/// </summary>
public abstract class MyDataTool(IParkingBackendClient backend) : AssistantTool
{
    public const string NotAvailable = "NOT_AVAILABLE";

    public override bool RequiresAuthentication => true;

    protected abstract string Path { get; }

    protected abstract object Shape(JsonElement data);

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        context.RequireUserId();
        return await backend.GetMineAsync(Path, ct) is { } data
            ? ToolResult.Ok(Shape(data))
            : ToolResult.Error(NotAvailable, "mình chưa lấy được thông tin này lúc này. Bạn xem trong mục tài khoản giúp mình nhé.");
    }

    /// <summary>Items of a list response: a bare array or a page object with items.</summary>
    internal static IEnumerable<JsonElement> ItemsOf(JsonElement data, int take) => Items(data, take);

    protected static IEnumerable<JsonElement> Items(JsonElement data, int take) =>
        (data.ValueKind == JsonValueKind.Array ? data
            : data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items
            : default).EnumerateArraySafe().Take(take);

    protected static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString() : null;

    protected static long Num(JsonElement e, string name) => long.TryParse(Str(e, name)?.Split('.')[0], out var n) ? n : 0;

    protected static string? Day(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), out var t) ? VietnamTime.Format(t) : Str(e, name);
}

internal static class JsonArrays
{
    public static IEnumerable<JsonElement> EnumerateArraySafe(this JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];
}

public sealed class GetMyParkingHistoryTool(IParkingBackendClient backend) : MyDataTool(backend)
{
    public override string Name => "get_my_parking_history";
    public override string Description => "Lịch sử đặt chỗ gần nhất của người dùng (10 lượt): bãi, ô, xe, giờ bắt đầu–kết thúc, số tiền, trạng thái. Dùng khi hỏi \"tuần trước mình đặt ở đâu\", \"mấy lần đặt gần đây tốn bao nhiêu\".";
    public override JsonObject? Parameters { get; } = ObjectOf();
    // The driver's own reservations: sessions/history is for lot staff only (Roles = LotOperators, live run 28/11)
    protected override string Path => "api/v1/reservations/mine?page=1&pageSize=10";

    protected override object Shape(JsonElement data)
    {
        var items = Items(data, 10).ToList();
        return new
        {
            reservations = items.Select(r => new
            {
                code = Str(r, "reservationCode"),
                lot = Str(r, "parkingLotName"),
                slot = Str(r, "slotCode"),
                plate = Str(r, "plateNumber"),
                from = Day(r, "startTime"),
                until = Day(r, "endTime"),
                amount = Money.Format(Num(r, "totalAmount")),
                status = Str(r, "status")
            }).ToList(),
            total_of_these_10 = Money.Format(items.Sum(r => Num(r, "totalAmount")))
        };
    }
}

public sealed class GetMyMonthlyPassesTool(IParkingBackendClient backend) : MyDataTool(backend)
{
    public override string Name => "get_my_monthly_passes";
    public override string Description => "Vé tháng của người dùng: bãi, gói, xe, ngày bắt đầu/hết hạn, trạng thái. Dùng khi hỏi \"vé tháng của mình còn hạn không\", \"khi nào hết hạn\".";
    public override JsonObject? Parameters { get; } = ObjectOf();
    protected override string Path => "api/v1/subscriptions/me";

    protected override object Shape(JsonElement data) => new
    {
        passes = Items(data, 10).Select(p => new
        {
            code = Str(p, "subscriptionCode"),
            lot = Str(p, "parkingLotName"),
            plan = Str(p, "planType") == "Fixed" ? "chỗ cố định" : "chỗ ngẫu nhiên",
            slot = Str(p, "slotCode"),
            plate = Str(p, "plateNumber"),
            from = Day(p, "startDate"),
            until = Day(p, "endDate"),
            monthly_fee = Money.Format(Num(p, "monthlyFee")),
            status = Str(p, "status")
        }).ToList()
    };
}

public sealed class GetMyLoyaltyTool(IParkingBackendClient backend) : MyDataTool(backend)
{
    public override string Name => "get_my_loyalty";
    public override string Description => "Điểm thưởng SPACEIN của người dùng: điểm hiện có, hạng, điểm cần để lên hạng, điểm tối thiểu để đổi. Dùng khi hỏi \"mình có bao nhiêu điểm\", \"hạng gì\".";
    public override JsonObject? Parameters { get; } = ObjectOf();
    protected override string Path => "api/v1/wallet/loyalty";

    protected override object Shape(JsonElement d) => new
    {
        points = Num(d, "availablePoints"),
        tier = Str(d, "tier"),
        next_tier = Str(d, "nextTier"),
        next_tier_target_points = Num(d, "nextTierTargetPoints"),
        minimum_redeem_points = Num(d, "minimumRedeemPoints")
    };
}

public sealed class GetMyVouchersTool(IParkingBackendClient backend) : MyDataTool(backend)
{
    public override string Name => "get_my_vouchers";
    public override string Description => "Voucher giảm giá người dùng đang có: mã, giảm bao nhiêu, đơn tối thiểu, hạn dùng, trạng thái.";
    public override JsonObject? Parameters { get; } = ObjectOf();
    protected override string Path => "api/v1/wallet/loyalty/vouchers";

    protected override object Shape(JsonElement data) => new
    {
        vouchers = Items(data, 10).Select(v => new
        {
            code = Str(v, "code"),
            title = Str(v, "title"),
            discount = Money.Format(Num(v, "discountAmount")),
            min_order = Money.Format(Num(v, "minOrderAmount")),
            expires = Day(v, "expiresAt"),
            status = Str(v, "status")
        }).ToList()
    };
}

public sealed partial class GetMyNotificationsTool(IParkingBackendClient backend) : MyDataTool(backend)
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\d{4,}")]
    private static partial System.Text.RegularExpressions.Regex CodeRegex();

    internal static string? Body(string? body) =>
        body is null ? null : CodeRegex().Replace(body.Length > 160 ? body[..160] + "…" : body, "••••");

    public override string Name => "get_my_notifications";
    public override string Description => "Các thông báo gần nhất của người dùng (tiêu đề, nội dung, đã đọc chưa). Dùng khi hỏi \"có thông báo gì mới\".";
    public override JsonObject? Parameters { get; } = ObjectOf();
    protected override string Path => "api/v1/notifications?page=1&pageSize=5";

    protected override object Shape(JsonElement data) => new
    {
        notifications = Items(data, 5).Select(n => new
        {
            title = Str(n, "title"),
            // Bodies may carry codes (OTP, booking PIN): the model sees the start only, never a digit run
            body = Body(Str(n, "body")),
            read = Str(n, "isRead") == "True" || Str(n, "isRead") == "true",
            at = Day(n, "createdAt")
        }).ToList()
    };
}

/// <summary>
/// DRAFTS to renew or cancel one of the user's monthly passes (plan GĐ 8, Khôi: writes are always drafts). The pass is looked up in
/// the user's own list by its code, so a model-made id can never target someone else's pass; only Confirm runs the write.
/// </summary>
public abstract class MonthlyPassDraftTool(IParkingBackendClient backend) : AssistantTool
{
    public override bool RequiresAuthentication => true;

    protected async Task<(JsonElement Pass, ToolResult? Error)> FindAsync(string? code, CancellationToken ct)
    {
        if (await backend.GetMineAsync("api/v1/subscriptions/me", ct) is not { } data)
            return (default, ToolResult.Error(MyDataTool.NotAvailable, "mình chưa lấy được danh sách vé tháng của bạn lúc này."));
        // Same reading as get_my_monthly_passes (array or page); only a live pass can be renewed or cancelled (review 28/11)
        var passes = MyDataTool.ItemsOf(data, 20).Where(p => Get(p, "status") is "Active" or "Pending" or "PendingPayment").ToList();
        var found = code is null && passes.Count == 1 ? passes[0]
            : passes.FirstOrDefault(p => p.TryGetProperty("subscriptionCode", out var c) && string.Equals(c.GetString(), code, StringComparison.OrdinalIgnoreCase));
        return found.ValueKind == JsonValueKind.Object
            ? (found, null)
            : (default, ToolResult.Error("PASS_CHOICE_NEEDED", passes.Count == 0 ? "bạn chưa có vé tháng nào."
                : $"bạn muốn chọn vé tháng nào: {string.Join(", ", passes.Select(p => p.TryGetProperty("subscriptionCode", out var c) ? c.GetString() : null).OfType<string>())}?",
                "Hỏi người dùng chọn một mã vé tháng rồi gọi lại với pass_code."));
    }

    protected static string Get(JsonElement p, string name) => p.TryGetProperty(name, out var v) ? v.ToString() : "";
}

public sealed class PrepareRenewMonthlyPassTool(IParkingBackendClient backend) : MonthlyPassDraftTool(backend)
{
    public override string Name => "prepare_renew_monthly_pass";
    public override string Description => "Soạn BẢN NHÁP gia hạn vé tháng của người dùng thêm N tháng (1–12). Người dùng bấm 'Xác nhận' thì mới tạo đơn gia hạn.";
    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("pass_code", Text("Mã vé tháng (SUB-…); bỏ trống nếu người dùng chỉ có một vé.")),
        Required("months", Integer("Số tháng gia hạn, 1–12.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("months") is not { } months || months is < 1 or > 12)
            return ToolResult.Error("MISSING_MONTHS", "bạn muốn gia hạn mấy tháng (1–12)?", "Hỏi số tháng.");
        var (pass, error) = await FindAsync(args.GetString("pass_code"), ct);
        if (error is not null) return error;
        var fee = long.TryParse(Get(pass, "monthlyFee").Split('.')[0], out var f) ? f : 0;
        var summary = $"Gia hạn vé tháng {Get(pass, "subscriptionCode")} tại {Get(pass, "parkingLotName")} thêm {months} tháng" +
                      (fee > 0 ? $", khoảng {months} × {Money.Format(fee)} = {Money.Format(fee * months)} (số chính xác khi thanh toán)." : ".");
        var pending = new PendingAction(PendingAction.NewId(), PendingActionKind.RenewMonthlyPass, context.RequireUserId(), summary,
            context.Now.Add(context.PendingActionTtl), TargetId: Get(pass, "id"), Months: months);
        return ToolResult.AwaitingConfirmation(pending, new { draft_summary = summary, instruction = "CHƯA gia hạn. Nhắc người dùng bấm 'Xác nhận'." });
    }
}

public sealed class PrepareCancelMonthlyPassTool(IParkingBackendClient backend) : MonthlyPassDraftTool(backend)
{
    public override string Name => "prepare_cancel_monthly_pass";
    public override string Description => "Soạn BẢN NHÁP huỷ vé tháng của người dùng. Người dùng bấm 'Xác nhận' thì mới huỷ; hoàn tiền theo chính sách của hệ thống.";
    public override JsonObject? Parameters { get; } = ObjectOf(Optional("pass_code", Text("Mã vé tháng (SUB-…); bỏ trống nếu chỉ có một vé.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var (pass, error) = await FindAsync(args.GetString("pass_code"), ct);
        if (error is not null) return error;
        var refund = Get(pass, "cancellationRefundPercent") is { Length: > 0 } pct ? $" Hệ thống hoàn {pct}% theo chính sách." : "";
        var summary = $"Huỷ vé tháng {Get(pass, "subscriptionCode")} tại {Get(pass, "parkingLotName")} (hết hạn {Get(pass, "endDate")[..Math.Min(10, Get(pass, "endDate").Length)]}).{refund}";
        var pending = new PendingAction(PendingAction.NewId(), PendingActionKind.CancelMonthlyPass, context.RequireUserId(), summary,
            context.Now.Add(context.PendingActionTtl), TargetId: Get(pass, "id"));
        return ToolResult.AwaitingConfirmation(pending, new { draft_summary = summary, instruction = "CHƯA huỷ. Nhắc người dùng bấm 'Xác nhận'." });
    }
}
