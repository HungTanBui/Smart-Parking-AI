namespace SmartParking.Assistant.Application.Assistant;

public enum TaskFlow { None, Reservation, MonthlyPass, Cancellation }

/// <summary>Who stated a slot value; a higher value is trusted more and is never overwritten by a lower one.</summary>
public enum SlotSource { Model = 0, Backend = 1, User = 2 }

/// <summary>The slot the server's last question asked for: a bare answer ("9h", "cái đầu") is read as that slot first.</summary>
public enum AskedSlot { None, Lot, Vehicle, Start, EndOrDuration, Date, Months, PlanType }

public sealed record Slot<T>(T Value, SlotSource Source, int Turn);

/// <summary>
/// What the user is drafting in this conversation (slot design 03/12): one source of truth that survives the 16-message history window.
/// Immutable: a turn works on a copy and the orchestrator commits it together with the history, so a failed turn leaves no trace.
/// Primitive values only (no Backend models) so it serialises as is when conversations move to a shared store.
/// </summary>
public sealed record TaskSlots
{
    public TaskFlow Flow { get; init; }

    /// <summary>Chat turns committed in this conversation; a slot's <see cref="Slot{T}.Turn"/> says when it was stated.</summary>
    public int Turn { get; init; }

    public AskedSlot Asked { get; init; }

    /// <summary>This turn adds a draft beside the main one ("thêm xe … nữa"): the main slots are left as they are.</summary>
    public bool SideDraft { get; init; }

    public Slot<int>? LotId { get; init; }

    /// <summary>The lot's name from the Backend list, to repeat back; never the user's spelling.</summary>
    public string? LotName { get; init; }

    /// <summary>Lots sharing the name the user said ("bãi A"): the open "which lot" question.</summary>
    public IReadOnlyList<int> LotCandidates { get; init; } = [];

    /// <summary>Lots replaced by a later one, newest last (at most 3), for "quay lại bãi lúc nãy".</summary>
    public IReadOnlyList<int> PreviousLotIds { get; init; } = [];

    /// <summary>Normalised by the Backend list when registered, else as typed.</summary>
    public Slot<string>? Plate { get; init; }

    /// <summary>The plate is one of the user's registered vehicles.</summary>
    public bool PlateVerified { get; init; }

    /// <summary>Registered plates of the open "which car" / "did you mean" question.</summary>
    public IReadOnlyList<string> PlateCandidates { get; init; } = [];

    /// <summary>"xe xăng" / "xe điện" said before a car was settled.</summary>
    public bool? Electric { get; init; }

    public Slot<DateOnly>? Date { get; init; }
    public Slot<TimeOnly>? Start { get; init; }

    /// <summary>Set when the user's last word on the length was a duration ("2 tiếng"); then <see cref="End"/> is null.</summary>
    public Slot<int>? DurationMinutes { get; init; }

    /// <summary>Set when the user's last word on the length was an end clock ("đến 9h"); then <see cref="DurationMinutes"/> is null.</summary>
    public Slot<TimeOnly>? End { get; init; }

    /// <summary>"bây giờ", "từ giờ đến 6h": the start is the current time, the one start a model value may fill.</summary>
    public bool StartNow { get; init; }

    public Slot<int>? Months { get; init; }

    /// <summary>"Fixed" or "Random".</summary>
    public Slot<string>? PlanType { get; init; }

    /// <summary>Only an id a tool result or the user's own "#5" showed (<see cref="ToolCallRepair.BookingIdSeen"/>).</summary>
    public Slot<int>? ReservationId { get; init; }

    /// <summary>The main draft on screen built from these slots.</summary>
    public string? DraftId { get; init; }

    /// <summary>Error code that refused the main draft at confirmation (lot policy not accepted, unpaid hold).</summary>
    public string? BlockedBy { get; init; }

    /// <summary>Minutes of the stay: the duration, or the end minus the start (overnight adds a day).</summary>
    public int? StayMinutes
    {
        get
        {
            if (DurationMinutes is { } duration) return duration.Value;
            if (Start is not { } start || End is not { } end) return null;
            var minutes = (int)(end.Value - start.Value).TotalMinutes;   // TimeOnly subtraction wraps past midnight
            return minutes > 0 ? minutes : 24 * 60;
        }
    }

    /// <summary>The start as a Vietnam time, when both the day and the clock are known.</summary>
    public DateTimeOffset? StartAt => Date is { } d && Start is { } s
        ? new DateTimeOffset(d.Value.ToDateTime(s.Value), VietnamTime.Offset)
        : null;
}
