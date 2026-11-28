namespace SmartParking.Assistant.Application.Assistant;

public sealed record PendingActionOutcome(bool Success, string Message, string? ErrorCode, IReadOnlyList<AssistantAction> Actions);

/// <summary>
/// Executes a draft AFTER the user confirms. Bypasses the LLM: the reply is built from the Backend result,
/// so the model can't "misstate" that something was reserved/cancelled.
/// </summary>
public sealed class PendingActionExecutor(IParkingBackendClient backend, ILogger<PendingActionExecutor> logger)
{
    public async Task<PendingActionOutcome> ExecuteAsync(PendingAction action, CancellationToken ct)
    {
        var outcome = action.Kind switch
        {
            PendingActionKind.CreateReservation => await CreateReservationAsync(action, ct),
            PendingActionKind.CancelReservation => await CancelReservationAsync(action, ct),
            PendingActionKind.CreateMonthlyPass => await CreateMonthlyPassAsync(action, ct),
            _ => new PendingActionOutcome(false, "Thao tác không được hỗ trợ.", "UNSUPPORTED_ACTION", [])
        };

        // Audit log (SRS: log every important action: reservation, cancellation...)
        logger.LogInformation("Pending action {ActionId} ({Kind}) of user {UserId} executed: success={Success} code={Code}",
            action.Id, action.Kind, action.UserId, outcome.Success, outcome.ErrorCode);
        return outcome;
    }

    private async Task<PendingActionOutcome> CreateReservationAsync(PendingAction action, CancellationToken ct)
    {
        var result = await backend.CreateReservationAsync(action.UserId, action.Reservation!, ct);
        if (!result.Success)
            return new PendingActionOutcome(false, $"Chưa đặt được chỗ: {result.ErrorMessage}", result.ErrorCode, []);

        var r = result.Value!;
        var message =
            $"Đã tạo đặt chỗ #{r.Id} tại {r.LotName}, ô {r.SlotCode}, " +
            $"từ {VietnamTime.Format(r.StartTime)} đến {VietnamTime.Format(r.EndTime)}. " +
            (r.HoldExpiresAt is { } hold
                ? $"Vui lòng thanh toán {Money.Format(r.EstimatedFee)} trước {VietnamTime.Format(hold)}, quá hạn đặt chỗ sẽ tự huỷ."
                : "");

        var lot = await backend.GetParkingLotAsync(r.LotId, ct);
        var actions = new List<AssistantAction>();
        if (lot is not null) actions.Add(AssistantAction.Navigate(lot));
        if (!r.IsPaid) actions.Add(AssistantAction.OpenPayment(r));
        return new PendingActionOutcome(true, message, null, actions);
    }

    private async Task<PendingActionOutcome> CreateMonthlyPassAsync(PendingAction action, CancellationToken ct)
    {
        var result = await backend.CreateMonthlyPassAsync(action.UserId, action.MonthlyPass!, ct);
        if (!result.Success)
            return new PendingActionOutcome(false, $"Chưa đăng ký được vé tháng: {result.ErrorMessage}", result.ErrorCode, []);

        var p = result.Value!;
        var message = $"Đã đăng ký vé tháng {p.Code} tại {p.LotName} ({(p.PlanType == "Fixed" ? "chỗ cố định" : "chỗ ngẫu nhiên")}), " +
                      $"từ {p.StartDate:dd/MM/yyyy} đến {p.EndDate:dd/MM/yyyy}. " +
                      (p.HoldExpiresAt is { } hold
                          ? $"Vui lòng thanh toán {Money.Format(p.TotalAmount)} trước {VietnamTime.Format(hold)} ở mục Vé tháng, quá hạn đăng ký sẽ tự huỷ."
                          : "");
        return new PendingActionOutcome(true, message, null, []);
    }

    private async Task<PendingActionOutcome> CancelReservationAsync(PendingAction action, CancellationToken ct)
    {
        var result = await backend.CancelReservationAsync(action.UserId, action.ReservationId!.Value, ct);
        if (!result.Success)
            return new PendingActionOutcome(false, $"Chưa huỷ được: {result.ErrorMessage}", result.ErrorCode, []);

        var quote = result.Value!;
        var refund = quote.RefundAmount > 0
            ? $"Số tiền hoàn {Money.Format(quote.RefundAmount)} ({quote.RefundPercent}%) sẽ được xử lý trong 3–5 ngày làm việc."
            : quote.Note;
        return new PendingActionOutcome(true, $"Đã huỷ đặt chỗ #{quote.Reservation.Id}. {refund}", null, []);
    }
}
