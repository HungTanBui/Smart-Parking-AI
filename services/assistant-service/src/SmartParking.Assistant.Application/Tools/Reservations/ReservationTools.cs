using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using static SmartParking.Assistant.Application.Tools.JsonSchema;

namespace SmartParking.Assistant.Application.Tools.Reservations;

public sealed class PrepareReservationTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "prepare_reservation";

    public override string Description =>
        "Soạn BẢN NHÁP đặt chỗ (chưa đặt thật). Backend kiểm tra bãi, xe, giờ mở cửa, trùng lịch và báo phí ước tính; " +
        "người dùng phải bấm 'Xác nhận' trên màn hình thì mới đặt. Cần đủ: bãi, giờ bắt đầu, thời lượng — thiếu thì hỏi lại; biển số bỏ trống thì máy chủ dùng xe đã đăng ký.";

    public override bool RequiresAuthentication => true;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("lot_id", Integer("ID bãi đỗ.")),
        Optional("plate_number", Text("Biển số xe người dùng đã nói, vd 51K-123.45. Bỏ trống nếu họ chưa nói: máy chủ dùng xe đã đăng ký.")),
        Required("start_time", Text("Giờ bắt đầu, ISO 8601 giờ Việt Nam, vd 2026-09-30T18:00.")),
        Required("duration_minutes", Integer("Thời lượng đặt, phút (30–10080, tối đa 7 ngày).")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        var lotId = args.GetInt("lot_id");
        var plate = args.GetString("plate_number");
        var start = args.GetDateTime("start_time");
        var duration = args.GetInt("duration_minutes");

        var missing = new List<string>();
        if (lotId is null) missing.Add("bãi đỗ");
        if (plate is null) missing.Add("biển số xe");
        if (start is null) missing.Add("giờ bắt đầu");
        if (duration is null) missing.Add("thời lượng");
        if (missing.Count > 0)
            // Keep ErrorMessage natural for users because the model echoes it; model instruction belongs in NextStep.
            return ToolResult.Error("MISSING_FIELDS",
                $"mình cần thêm {string.Join(", ", missing)} để soạn bản nháp, bạn cho mình biết nhé?",
                "Hỏi người dùng các thông tin còn thiếu rồi gọi lại prepare_reservation.");

        var userId = context.RequireUserId();
        var request = new ReservationRequest(lotId!.Value, plate!, start!.Value, duration!.Value);
        var validation = await backend.ValidateReservationAsync(userId, request, ct);
        if (!validation.Success)
            return ToolResult.Error(validation.ErrorCode!, validation.ErrorMessage!);

        var draft = validation.Value!;
        var summary =
            $"Đặt chỗ tại {draft.Lot.Name} cho xe {draft.PlateNumber}, " +
            $"từ {VietnamTime.Format(draft.StartTime)} đến {VietnamTime.Format(draft.EndTime)}, " +
            $"phí ước tính {Money.Format(draft.Fee.Amount)}. Sau khi xác nhận, chỗ được giữ 15 phút chờ thanh toán.";

        var pending = new PendingAction(PendingAction.NewId(), PendingActionKind.CreateReservation, userId, summary,
            context.Now.Add(context.PendingActionTtl), Reservation: request with { PlateNumber = draft.PlateNumber });

        return ToolResult.AwaitingConfirmation(pending, new
        {
            draft_summary = summary,
            lot = LotView.From(draft.Lot),
            fee_breakdown = draft.Fee.Breakdown,
            instruction = "CHƯA đặt. Tóm tắt bản nháp và nhắc người dùng bấm 'Xác nhận' trên màn hình. Không được nói đã đặt thành công."
        });
    }
}

public sealed class PrepareCancellationTool(IParkingBackendClient backend) : AssistantTool
{
    public override string Name => "prepare_cancellation";

    public override string Description =>
        "Soạn BẢN NHÁP huỷ một đặt chỗ (chưa huỷ thật), kèm mức hoàn tiền theo chính sách. " +
        "Người dùng phải bấm 'Xác nhận' trên màn hình thì mới huỷ. Nếu chưa biết mã đặt chỗ, gọi get_my_reservations trước.";

    public override bool RequiresAuthentication => true;

    public override JsonObject? Parameters { get; } = ObjectOf(
        Required("reservation_id", Integer("Mã đặt chỗ cần huỷ.")));

    public override async Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct)
    {
        if (args.GetInt("reservation_id") is not { } reservationId)
            return ToolResult.Error("MISSING_RESERVATION_ID", "Thiếu mã đặt chỗ. Hãy tra get_my_reservations hoặc hỏi người dùng.");

        var userId = context.RequireUserId();
        var preview = await backend.PreviewCancellationAsync(userId, reservationId, ct);
        if (!preview.Success)
        {
            return preview.ErrorCode == "RESERVATION_NOT_CANCELLABLE"
                ? new ToolResult { Success = false, ErrorCode = preview.ErrorCode, ErrorMessage = preview.ErrorMessage, Actions = [AssistantAction.OpenBookings()] }
                : ToolResult.Error(preview.ErrorCode!, preview.ErrorMessage!);
        }

        var quote = preview.Value!;
        var pending = CancellationDraft(quote, userId, context.Now.Add(context.PendingActionTtl));

        return ToolResult.AwaitingConfirmation(pending, new
        {
            draft_summary = pending.Summary,
            refund_percent = quote.RefundPercent,
            refund_amount = Money.Format(quote.RefundAmount),
            instruction = "CHƯA huỷ. Tóm tắt và nhắc người dùng bấm 'Xác nhận' trên màn hình. Không được nói đã huỷ thành công."
        });
    }

    /// <summary>The cancellation draft of a quoted reservation; also offered when an unpaid hold blocks a new booking.</summary>
    internal static PendingAction CancellationDraft(CancellationQuote quote, string userId, DateTimeOffset expiresAt)
    {
        var r = quote.Reservation;
        var summary =
            $"Huỷ đặt chỗ #{r.Id} tại {r.LotName} (xe {r.PlateNumber}, bắt đầu {VietnamTime.Format(r.StartTime)}). " +
            $"Hoàn tiền: {quote.RefundPercent}% ({Money.Format(quote.RefundAmount)}). {quote.Note}";
        return new PendingAction(PendingAction.NewId(), PendingActionKind.CancelReservation, userId, summary, expiresAt, ReservationId: r.Id);
    }
}
