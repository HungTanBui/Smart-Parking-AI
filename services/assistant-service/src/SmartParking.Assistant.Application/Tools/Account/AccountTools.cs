using System.Text.Json.Nodes;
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

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var userId = context.RequireUserId();
        var plate = args.GetString("plate_number");

        if (plate is not null)
        {
            var vehicles = await backend.GetUserVehiclesAsync(userId, ct);
            if (!vehicles.Any(v => PlateNumber.AreEqual(v.PlateNumber, plate)))
                return ToolResult.Error("VEHICLE_NOT_OWNED",
                    $"Biển số {plate} không thuộc tài khoản này. Chỉ có thể tra xe người dùng đã đăng ký.");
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
                slot_code = s.SlotCode,
                check_in_time = VietnamTime.Format(s.CheckInTime),
                parked_minutes = (int)(context.Now - s.CheckInTime).TotalMinutes,
                estimated_fee_so_far = Money.Format(s.EstimatedFee)
            }).ToList(),
            note = matched.Count == 0 ? "Không có xe nào của người dùng đang trong bãi." : null
        }, actions);
    }
}

public sealed class GetMyReservationsTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "get_my_reservations";
    public override string Description => "Xem các đặt chỗ của người dùng (sắp tới, chờ thanh toán, đã huỷ, đã hoàn thành).";
    public override bool RequiresAuthentication => true;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Optional("scope", Text("'upcoming' = chỉ đặt chỗ còn hiệu lực (mặc định), 'all' = toàn bộ lịch sử.", "upcoming", "all")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var reservations = await backend.GetUserReservationsAsync(context.RequireUserId(), ct);
        var upcomingOnly = args.GetString("scope") != "all";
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
