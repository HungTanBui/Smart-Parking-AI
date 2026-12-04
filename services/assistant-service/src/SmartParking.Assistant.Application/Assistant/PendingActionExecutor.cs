namespace SmartParking.Assistant.Application.Assistant;

/// <param name="Draft">A follow-up draft the user may confirm (cancel the unpaid hold that blocks the booking); never executed here.</param>
public sealed record PendingActionOutcome(bool Success, string Message, string? ErrorCode, IReadOnlyList<AssistantAction> Actions, PendingAction? Draft = null);

/// <summary>
/// Executes a draft AFTER the user confirms. Bypasses the LLM: the reply is built from the Backend result,
/// so the model can't "misstate" that something was reserved/cancelled.
/// </summary>
public sealed class PendingActionExecutor(IParkingBackendClient backend, ILogger<PendingActionExecutor> logger)
{
    /// <summary>Booking refuses a lot whose current policy the user has not accepted (Sprint 6). Only the user accepts it, on the booking page.</summary>
    public const string PolicyNotAccepted = "POLICY_NOT_ACCEPTED";

    /// <summary>Booking allows one unpaid hold per user: a new booking waits until that hold is paid or cancelled.</summary>
    public const string ActiveReservationExists = "ACTIVE_RESERVATION_EXISTS";

    public async Task<PendingActionOutcome> ExecuteAsync(PendingAction action, CancellationToken ct)
    {
        var outcome = action.Kind switch
        {
            PendingActionKind.CreateReservation => await CreateReservationAsync(action, ct),
            PendingActionKind.CancelReservation => await CancelReservationAsync(action, ct),
            PendingActionKind.CreateMonthlyPass => await CreateMonthlyPassAsync(action, ct),
            PendingActionKind.RenewMonthlyPass => await PassWriteAsync(action, $"api/v1/subscriptions/{action.TargetId}/renew", new { action.Months }, "gia hạn", ct),
            PendingActionKind.CancelMonthlyPass => await PassWriteAsync(action, $"api/v1/subscriptions/{action.TargetId}/cancel", null, "huỷ", ct),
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
        if (result.ErrorCode == PolicyNotAccepted)
        {
            // Consent stays the user's own tick in the chat card (or on the booking page): Navi asks for it and keeps the draft for after it
            var lotId = action.Reservation!.LotId;
            var policyLot = await backend.GetParkingLotAsync(lotId, ct)
                            ?? (await backend.GetParkingLotsAsync(ct)).FirstOrDefault(l => l.Id == lotId);
            if (policyLot is null)   // no lot code for a button: say what to do without promising a page to open
                return new PendingActionOutcome(false,
                    "Chưa đặt được chỗ: bãi này yêu cầu bạn đọc và đồng ý chính sách bãi đỗ trước khi đặt. Sau khi bạn đồng ý chính sách " +
                    "ở bước đặt chỗ của bãi, nhắn \"đặt lại\" để mình hiện lại bản nháp này nhé.", result.ErrorCode, []);
            return new PendingActionOutcome(false,
                $"Chưa đặt được chỗ: bãi {policyLot.Name} yêu cầu bạn đọc và đồng ý chính sách bãi đỗ trước khi đặt. Bạn đọc chính sách ngay bên dưới, " +
                "đánh dấu \"Tôi đã đọc và đồng ý chính sách bãi đỗ\" rồi bấm \"Đồng ý và tiếp tục đặt chỗ\", mình sẽ hiện lại bản nháp để bạn xác nhận nhé.",
                result.ErrorCode, [AssistantAction.OpenLotPolicy(policyLot)]);
        }
        if (result.ErrorCode == ActiveReservationExists)
            return await UnpaidHoldAsync(action, result.ErrorMessage, ct);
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

    /// <summary>
    /// Echoing Booking's "pay or cancel your hold first" left the user stuck (QA 02/12): name the hold, offer its payment card and a
    /// cancellation draft the user confirms. Nothing is paid or cancelled here; the booking draft is kept for "đặt lại".
    /// </summary>
    private async Task<PendingActionOutcome> UnpaidHoldAsync(PendingAction action, string? backendMessage, CancellationToken ct)
    {
        const string retry = "nhắn \"đặt lại\" để mình hiện lại bản nháp mới nhé.";
        ReservationInfo? hold = null;
        try
        {
            var now = VietnamTime.Now;
            hold = (await backend.GetUserReservationsAsync(action.UserId, ct))
                .Where(r => r.Status == ReservationStatus.PendingPayment && !r.IsPaid)
                .OrderByDescending(r => r.HoldExpiresAt > now).ThenByDescending(r => r.HoldExpiresAt)
                .FirstOrDefault();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not look up the unpaid hold of user {UserId}", action.UserId);
        }
        if (hold is null)
            return new PendingActionOutcome(false, $"Chưa đặt được chỗ: {backendMessage} Sau khi thanh toán hoặc huỷ lượt đó, {retry}",
                ActiveReservationExists, []);

        PendingAction? cancel = null;
        try
        {
            var preview = await backend.PreviewCancellationAsync(action.UserId, hold.Id, ct);
            if (preview.Success) cancel = PrepareCancellationTool.CancellationDraft(preview.Value!, action.UserId, VietnamTime.Now);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BackendSessionExpiredException)
        {
            logger.LogWarning(ex, "Could not preview the cancellation of hold {ReservationId}", hold.Id);
        }

        var message =
            $"Chưa đặt được chỗ: bạn đang giữ chỗ #{hold.Code ?? hold.Id.ToString()} tại {hold.LotName} (xe {hold.PlateNumber}, " +
            $"{VietnamTime.Format(hold.StartTime)} – {VietnamTime.Format(hold.EndTime)}), chưa thanh toán {Money.Format(hold.EstimatedFee)}" +
            (hold.HoldExpiresAt is { } until ? $", giữ đến {VietnamTime.Format(until)}" : "") +
            ". Mỗi lần chỉ giữ được một lượt chưa thanh toán. Bạn thanh toán lượt này ngay bên dưới, " +
            (cancel is not null ? "hoặc bấm Xác nhận ở bản nháp huỷ nếu không cần nữa" : "hoặc huỷ lượt đó trong mục Đặt chỗ của tôi") +
            $"; xong thì {retry}";
        return new PendingActionOutcome(false, message, ActiveReservationExists, [AssistantAction.OpenPayment(hold)], cancel);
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

    /// <summary>Renew / cancel a monthly pass; the reply is built from what the Backend returned, never from the model.</summary>
    private async Task<PendingActionOutcome> PassWriteAsync(PendingAction action, string path, object? body, string verb, CancellationToken ct)
    {
        if (!Guid.TryParse(action.TargetId, out _))
            return new PendingActionOutcome(false, "Thao tác không hợp lệ.", "INVALID_TARGET", []);
        var result = await backend.PostMineAsync(path, body, ct);
        if (!result.Success)
            return new PendingActionOutcome(false, $"Chưa {verb} được vé tháng: {result.ErrorMessage}", result.ErrorCode, []);
        var d = result.Value;
        string? Field(string name) => d.ValueKind == System.Text.Json.JsonValueKind.Object && d.TryGetProperty(name, out var v) ? v.ToString() : null;
        var amount = long.TryParse(Field("amount") ?? Field("totalAmount"), out var a) ? a : 0;
        var until = DateTimeOffset.TryParse(Field("newEndDate") ?? Field("endDate"), out var e) ? $" đến {VietnamTime.Format(e)}" : "";
        return new PendingActionOutcome(true, verb == "huỷ"
            ? $"Đã huỷ vé tháng{(Field("subscriptionCode") is { } code ? $" {code}" : "")}."
            : $"Đã tạo đơn gia hạn vé tháng{until}{(amount > 0 ? $", cần thanh toán {Money.Format(amount)} ở mục Vé tháng" : "")}.", null, []);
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
