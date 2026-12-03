using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.Account;

public sealed class GetMyVehiclesTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "get_my_vehicles";
    public override string Description => "Liệt kê các xe người dùng hiện tại đã đăng ký (biển số, hãng, mẫu, màu, xe điện).";
    public override bool RequiresAuthentication => true;

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var vehicles = await backend.GetUserVehiclesAsync(context.RequireUserId(), ct);
        return ToolResult.Ok(new { total = vehicles.Count, vehicles });
    }
}

public sealed class FindMyCarTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "find_my_car";

    public override string Description =>
        "Tìm xe CỦA NGƯỜI DÙNG đang đỗ ở bãi nào, tầng/ô nào, vào lúc nào, phí tạm tính. " +
        "Chỉ tra được xe thuộc tài khoản của họ (không tra xe người khác).";

    public override bool RequiresAuthentication => true;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("plate_number", Text("Biển số cần tìm (vd 51K-123.45). Bỏ trống để lấy mọi xe của người dùng đang trong bãi.")));

    /// <summary>Finds the user's parked vehicles and formats session and camera times in Vietnam time.</summary>
    /// <param name="args">The optional plate number to look up.</param>
    /// <param name="context">The authenticated user and current time.</param>
    /// <param name="ct">The token that cancels backend requests.</param>
    /// <returns>The matching sessions and navigation actions, or a vehicle ownership error.</returns>
    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var userId = context.RequireUserId();
        var plate = args.GetString("plate_number");

        if (plate is not null)
        {
            var vehicles = await backend.GetUserVehiclesAsync(userId, ct);
            if (!vehicles.Any(v => PlateNumber.AreEqual(v.PlateNumber, plate)))
                // Never echo an unowned plate back to the user.
                return ToolResult.Error("VEHICLE_NOT_OWNED",
                    "biển số này không thuộc tài khoản của bạn nên mình không tra được. Mình chỉ xem được xe bạn đã đăng ký.");
        }

        var sessions = await backend.GetActiveSessionsAsync(userId, ct);
        var matched = plate is null ? sessions : sessions.Where(s => PlateNumber.AreEqual(s.PlateNumber, plate)).ToList();

        var actions = new List<AssistantAction>();
        foreach (var lotId in matched.Select(s => s.LotId).Distinct())
        {
            if (await backend.GetParkingLotAsync(lotId, ct) is { } lot)
                actions.Add(AssistantAction.Navigate(lot));
        }

        return ToolResult.Ok(new
        {
            total = matched.Count,
            sessions = matched.Select(s => new
            {
                plate_number = s.PlateNumber,
                lot_name = s.LotName,
                floor = s.Floor,
                slot_code = s.Camera?.SlotCode ?? s.SlotCode,          // where the camera sees the car is where it is
                assigned_slot_code = s.Camera is { } c && c.SlotCode != s.SlotCode ? s.SlotCode : null,
                located_by = s.Camera is { } seen ? $"camera AI lúc {seen.ObservedAt.ToVietnam():HH:mm}" : "ghi nhận lúc vào bãi",
                spot_warning = SpotWarning(s),
                check_in_time = VietnamTime.Format(s.CheckInTime),
                parked_minutes = (int)(context.Now - s.CheckInTime).TotalMinutes,
                estimated_fee_so_far = Money.Format(s.EstimatedFee),
                // The multiplier locked at entry is not returned by the Backend, so the fee so far is at the normal price
                fee_note = "Phí tạm tính theo bảng giá thường, chưa gồm hệ số giá động nếu có."
            }).ToList(),
            note = matched.Count == 0 ? "Không có xe nào của người dùng đang trong bãi." : null
        }, actions);
    }

    /// <summary>A sentence the user can read (the model often reads it verbatim). Unverified is for staff – not shown to customers.</summary>
    internal static string? SpotWarning(ParkingSessionInfo s) => s.Camera switch
    {
        { Status: "WrongVehicle" or "Unexpected" } c =>
            $"Camera thấy xe đang đỗ ở ô {c.SlotCode}, đây là ô dành cho khách khác đặt trước, không phải ô của bạn ({s.SlotCode}). " +
            "Bạn vui lòng dời xe về đúng ô; cảnh báo chỉ thành vi phạm sau khi nhân viên xác nhận.",
        { Status: "WrongType" } c =>
            $"Camera thấy xe đang đỗ ở ô {c.SlotCode}, ô này không dành cho loại xe của bạn. Bạn vui lòng dời xe về ô {s.SlotCode}.",
        _ => null
    };
}

public sealed class GetMyAccountTool(IParkingBackendClient backend, IOptions<AssistantOptions> options) : AssistantTool
{
    private const int MaxReceipts = 5;

    public override string Name => "get_my_account";
    public override string Description =>
        "Tài khoản của người dùng: vé tháng (còn hạn đến ngày nào, bãi nào, xe nào), khoản phí chưa thanh toán và tài khoản có đang " +
        "bị khoá đặt chỗ vì còn nợ không, hoá đơn đã thanh toán gần đây. Dùng cho 'vé tháng của tôi', 'tôi còn nợ không', " +
        "'sao tôi không đặt chỗ được', 'hoá đơn tháng này'.";
    public override bool RequiresAuthentication => true;
    public override bool IsEnabled => options.Value.ExtendedTools;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("section", Text("Phần cần xem; bỏ trống = tất cả.", "subscriptions", "payments", "receipts")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var account = await backend.GetAccountAsync(context.RequireUserId(), ct);
        var section = args.GetString("section");
        bool Show(string name) => section is null || section == name;

        return ToolResult.Ok(new
        {
            subscriptions = Show("subscriptions")
                ? account.Subscriptions.Select(s => new
                {
                    lot_name = s.LotName,
                    type = s.Type == "random" ? "chỗ ngẫu nhiên" : "chỗ cố định 24/7",
                    plate_number = s.PlateNumber,
                    slot_code = s.SlotCode,
                    valid_until = VietnamTime.Format(s.ValidUntil),
                    days_left = Math.Max(0, (int)Math.Ceiling((s.ValidUntil - context.Now).TotalDays)),
                    status = s.ValidUntil > context.Now ? "còn hạn" : "hết hạn"
                }).ToList()
                : null,
            outstanding_payments = Show("payments")
                ? account.OutstandingPayments.Select(p => new
                {
                    amount = Money.Format(p.Amount), reason = p.Reason, created_at = VietnamTime.Format(p.CreatedAt)
                }).ToList()
                : null,
            total_outstanding = Show("payments") ? Money.Format(account.OutstandingPayments.Sum(p => p.Amount)) : null,
            booking_locked = Show("payments") ? account.BookingLocked : (bool?)null,
            recent_receipts = Show("receipts")
                ? account.Receipts.OrderByDescending(r => r.PaidAt).Take(MaxReceipts).Select(r => new
                {
                    lot_name = r.LotName, amount = Money.Format(r.Amount), payment_method = r.PaymentMethod,
                    paid_at = VietnamTime.Format(r.PaidAt), description = r.Description
                }).ToList()
                : null,
            note = account.BookingLocked && Show("payments")
                ? "Tài khoản đang bị khoá đặt chỗ cho tới khi thanh toán hết khoản nợ (thanh toán trong ứng dụng)."
                : null
        });
    }
}

public sealed partial class GetMyReservationsTool(IParkingBackendClient backend) : AssistantTool
{
    internal const string NotFound = "RESERVATION_NOT_FOUND";
    internal const int RecentLimit = 5;

    [GeneratedRegex(@"\bRES-\d{8}-\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex BookingCode();

    internal static bool ContainsBookingCode(string message) => BookingCode().IsMatch(message);

    internal static bool IsPublicBookingCode(string? value) => value is not null
        && BookingCode().Match(value) is { Success: true, Index: 0 } match && match.Length == value.Length;

    [GeneratedRegex(@"\b(?:gan day|lich su|da dat|truoc day|vua roi|tat ca)\b")]
    private static partial Regex PastAsked();

    public override string Name => "get_my_reservations";
    public override string Description => "Xem các đặt chỗ của người dùng (sắp tới, chờ thanh toán, đã huỷ, đã hoàn thành).";
    public override bool RequiresAuthentication => true;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("scope", Text($"'upcoming' = chỉ đặt chỗ còn hiệu lực (mặc định), 'all' = tối đa {RecentLimit} đặt chỗ mới nhất, gồm mọi trạng thái.", "upcoming", "all")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var userId = context.RequireUserId();
        // QA r3: a typed booking code was answered "no active booking" although it was never looked up
        var code = BookingCode().Match(context.UserMessage ?? "");
        // "gần đây", "lịch sử", "đã đặt" ask for past bookings too, which the model leaves on the upcoming default.
        var upcomingOnly = args.GetString("scope") != "all" && !PastAsked().IsMatch(TextSearch.Fold(context.UserMessage)) && !code.Success;
        IReadOnlyList<ReservationInfo> reservations;
        if (code.Success)
        {
            var found = await backend.FindReservationByCodeAsync(userId, code.Value, ct);
            if (found is null)
                return ToolResult.Error(NotFound,
                    $"mình không tìm thấy đặt chỗ mã {code.Value.ToUpperInvariant()} trong tài khoản của bạn. Bạn kiểm tra lại mã giúp mình nhé.");
            reservations = [found];
        }
        else
            reservations = upcomingOnly ? await backend.GetUserReservationsAsync(userId, ct)
                : await backend.GetRecentReservationsAsync(userId, RecentLimit, ct);
        var selected = upcomingOnly
            ? reservations.Where(r => r.Status is ReservationStatus.PendingPayment or ReservationStatus.Confirmed or ReservationStatus.CheckedIn).ToList()
            : reservations;

        return ToolResult.Ok(new
        {
            scope = upcomingOnly ? "upcoming" : "all",
            total = selected.Count,
            reservations = selected.Select(r => new
            {
                reservation_id = r.Id,
                code = r.Code,
                plate_number = r.PlateNumber,
                lot_id = r.LotId,
                lot_name = r.LotName,
                slot_code = r.SlotCode,
                start_time = VietnamTime.Format(r.StartTime),
                end_time = VietnamTime.Format(r.EndTime),
                status = r.Status,
                is_paid = r.IsPaid,
                pay_before = r.HoldExpiresAt is { } hold ? VietnamTime.Format(hold) : null,
                estimated_fee = Money.Format(r.EstimatedFee)
            }).ToList()
        });
    }
}
