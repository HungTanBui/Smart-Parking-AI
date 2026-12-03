using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SmartParking.Assistant.Application.Tools.ParkingLots;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>
/// Deterministic update of <see cref="TaskSlots"/> (slot design 03/12, 4.3). Pure: every method returns a new record, so the
/// orchestrator decides when a turn's copy is committed. <see cref="Apply"/> reads only the user's message of this turn (after
/// did-you-mean); <see cref="FromToolResult"/> reads the call that ran and its result. A value stated by the user always wins; a value
/// the model filled never overwrites one the user or the Backend gave, and keeps its Model source after the tool accepted it.
/// </summary>
internal static class SlotUpdater
{
    private const int MaxPreviousLots = 3;

    // A side question about price, policy, the way there or spaces left: it never moves the hours of the draft (review G-c).
    // A trailing "không"/"chưa" is the question particle ("còn chỗ không"); "mai không được, thứ 7 nhé" is an answer
    private static readonly Regex SideQuestionRegex = new(@"\?|\b(?:bao nhieu|o dau|the nao|thi sao|gia(?!\s+han)|phi|chinh sach|quy dinh|con cho|bao xa)\b|\b(?:khong|ko|chua)\s*$", RegexOptions.Compiled);

    // "cái đầu", "bãi đầu tiên", "cái thứ nhất": the first lot of the open choice
    private static readonly Regex FirstChoiceRegex = new(@"\b(?:cai|bai)\s+(?:dau|thu nhat)\b|\bdau tien\b", RegexOptions.Compiled);

    private static readonly Regex VehicleOrdinalRegex = new(
        @"\b(?<negated>(?:khong|ko|k|hok|hong|dung)\s+(?:(?:muon|can)\s+)?(?:(?:lay|chon|dung|phai|gui|dat)\s+(?:cho\s+)?)?)?xe\s+thu\s+(?<position>[0-9]+|nhat|mot|hai|ba|tu|bon|nam|sau|bay|tam|chin|muoi)\b",
        RegexOptions.Compiled);
    private static readonly string[] VehicleOrdinalWords = ["", "mot", "hai", "ba", "tu", "nam", "sau", "bay", "tam", "chin", "muoi"];
    private static readonly Regex VehiclePlatePrefixRegex = new(@"(?:^|[,;])\s*(?:(?:chon|lay)\s+)?(?:xe|bien(?:\s+so)?)\s+(?<prefix>[0-9]{2}[\s.-]*[a-z]{1,2}[0-9]?)(?:\s+(?:nhe|nha|di|a|vay))*\s*[.!]*(?=$|[,;])", RegexOptions.Compiled);
    private static readonly Regex OtherVehicleChoiceRegex = new(@"^(?:(?:a|thoi|khoan)[\s,]+)*(?:lay|chon|doi(?:\s+(?:sang|qua|thanh))?)\s+xe\s+(?:kia|khac|con lai)(?:\s+(?:di|nhe|nha|a))*[.!]*$", RegexOptions.Compiled);

    // "đúng", "ừ", "ok", "chuẩn rồi": yes to the server's "Ý bạn là 51A-123.45?"
    private static readonly Regex YesRegex = new(@"^(?:dung|u|uh|uk|ok|oke|chuan|phai|vang|da|co)(?:\s+(?:roi|vay|a|nhe|nha|the))*\s*[.!]*$", RegexOptions.Compiled);

    private static readonly Regex BookingIdRegex = new(@"(?:#\s*|\bma\s+(?:dat\s+cho\s+)?#?\s*)(?<id>\d+)", RegexOptions.Compiled);

    // The server's own question texts (ToolCallRepair.BookingQuestion): which slot a bare answer fills next turn
    private static readonly Regex AsksEndRegex = new(@"den may gio \(hoac trong bao lau\)", RegexOptions.Compiled);
    private static readonly Regex AsksStartRegex = new(@"tu may gio|dat luc .+ hay gio khac", RegexOptions.Compiled);
    private static readonly Regex AsksLotRegex = new(@"bai nao", RegexOptions.Compiled);
    private static readonly Regex DidYouMeanPlateRegex = new(@"\*\*(?<plate>[^*]+)\*\*", RegexOptions.Compiled);
    private static readonly Regex NearestLotRegex = new(@"\b(?:bai\s+(?:do\s+)?(?:xe\s+)?gan\s+(?:nhat|day|toi)|gan\s+(?:nhat|toi\s+nhat))\b", RegexOptions.Compiled);

    /// <summary>Whether the message may name a car, so the caller loads the vehicle list (it has no cache) only then.</summary>
    public static bool MayNameVehicle(TaskSlots slots, string message) =>
        slots.Asked == AskedSlot.Vehicle || PlateNumber.FindIn(message).Count > 0 || BookingPhrases.ElectricMention(message) is not null
        || Regex.IsMatch(TextSearch.Fold(message), @"\bxe\b");

    public static bool MentionsVehicleChoice(string folded) => VehicleOrdinalRegex.IsMatch(folded) || VehiclePlatePrefixRegex.IsMatch(folded);

    public static bool NamesOtherVehicle(string folded) => OtherVehicleChoiceRegex.IsMatch(folded.Trim());

    /// <summary>The slots after the user's message of a new turn.</summary>
    /// <param name="slots">The committed slots of the conversation.</param>
    /// <param name="message">The user's message of this turn, after a did-you-mean correction; never a server-made line.</param>
    /// <param name="now">Vietnam time of the turn.</param>
    /// <param name="lots">The Backend lot list, or null when it could not be loaded (no lot is written then).</param>
    /// <param name="vehicles">The user's registered vehicles, or null when not loaded (a typed plate is kept unverified).</param>
    /// <param name="history">The conversation, only to check that a booking id was really shown.</param>
    public static TaskSlots Apply(TaskSlots slots, string message, DateTimeOffset now, IReadOnlyList<ParkingLotInfo>? lots = null,
        IReadOnlyList<VehicleInfo>? vehicles = null, IReadOnlyList<LlmMessage>? history = null, GeoPoint? location = null)
    {
        var turn = slots.Turn + 1;
        var asked = slots.Asked;
        var s = slots with { Turn = turn, Asked = AskedSlot.None, SideDraft = false };
        var folded = TextSearch.Fold(message);

        // 1. Dropped: "thôi khỏi", "không đặt nữa"
        if (s.Flow != TaskFlow.None && BookingPhrases.IsDropOnly(message)) return new TaskSlots { Turn = turn };

        var inBooking = s.Flow == TaskFlow.Reservation || BookingPhrases.BookingRegex.IsMatch(folded);
        var browse = inBooking ? BookingPhrases.ExplicitBrowseRegex.IsMatch(folded) : BookingPhrases.BrowseRegex.IsMatch(folded);
        var side = (SideQuestionRegex.IsMatch(folded) && !BookingPhrases.BookingRegex.IsMatch(folded))
                   || browse || DirectionsGuard.AsksTravelOnly(message);

        // 2. Another flow named outright carries only the lot and car the user or Backend settled (Khôi Q2, review N4);
        //    a question about it ("vé tháng của mình còn hạn không") is not a switch
        var cancelId = BookingIdRegex.Match(folded) is { Success: true } idMatch && int.TryParse(idMatch.Groups["id"].Value, out var parsed) ? parsed : (int?)null;
        var flow = BookingPhrases.CancelRegex.IsMatch(folded) && cancelId is not null ? TaskFlow.Cancellation
            : BookingPhrases.MonthlyPassRegex.IsMatch(folded) || MonthMention.FindLength(message) is not null ? TaskFlow.MonthlyPass
            : BookingPhrases.BookingRegex.IsMatch(folded) ? TaskFlow.Reservation
            : s.Flow;
        if (flow != s.Flow && !side) s = SwitchFlow(s, flow);
        if (s.Flow == TaskFlow.Cancellation && flow == TaskFlow.Cancellation)
            return cancelId is { } id && history is not null && ToolCallRepair.BookingIdSeen(id, history)
                ? s with { ReservationId = Put(s.ReservationId, id, SlotSource.User, turn) }
                : s;

        // 3. A side draft ("cùng giờ, thêm xe 30A-678.90 nữa", "đặt thêm chỗ thứ 7 nữa") is built from a copy: main slots stay (N5).
        //    Read after the shift, which owns "thêm 1 tiếng"
        var shift = ShiftMention.Find(message);
        if (!side && shift is null && s.DraftId is not null && BookingPhrases.AnotherRegex.IsMatch(folded) && AddsAnother(s, message, now))
            return s with { SideDraft = true };

        var timed = false;
        if (!side)
        {
            (s, timed) = ApplyTimes(s, message, now, asked, shift, turn);
            if (s.Flow == TaskFlow.MonthlyPass) s = ApplyMonthly(s, message, turn);
        }

        // 4. Lot: a side question only fills a lot nothing else has asked for yet
        if (lots is not null && (!side || (s.Flow == TaskFlow.None && s.LotId is null)))
            s = ApplyLot(s, message, folded, lots, asked, turn, location);

        // 5. Car
        if (!side) s = ApplyVehicle(s, message, folded, vehicles, asked, turn);

        return s.Flow == TaskFlow.None && timed ? s with { Flow = TaskFlow.Reservation } : s;
    }

    private static TaskSlots SwitchFlow(TaskSlots s, TaskFlow flow) => s.Flow == TaskFlow.None
        ? s with { Flow = flow }
        : new TaskSlots
        {
            Flow = flow,
            Turn = s.Turn,
            LotId = s.LotId is { Source: >= SlotSource.Backend } lot ? lot : null,
            LotName = s.LotId is { Source: >= SlotSource.Backend } ? s.LotName : null,
            PreviousLotIds = s.PreviousLotIds,
            Plate = s.Plate is { Source: >= SlotSource.Backend } plate ? plate : null,
            PlateVerified = s.Plate is { Source: >= SlotSource.Backend } && s.PlateVerified
        };

    /// <summary>The message names a car or a day other than the main draft's, with "thêm"/"nữa"/"cả": a second draft, not a fix.</summary>
    private static bool AddsAnother(TaskSlots s, string message, DateTimeOffset now) =>
        PlateNumber.FindIn(message).LastOrDefault() is { } plate && !PlateNumber.AreEqual(plate, s.Plate?.Value)
        || DayMention.Find(message, now) is { } day && day.Date != s.Date?.Value;

    private static (TaskSlots Slots, bool Timed) ApplyTimes(TaskSlots s, string message, DateTimeOffset now, AskedSlot asked,
        ShiftMention.Shift? shift, int turn)
    {
        const SlotSource user = SlotSource.User;
        var vn = now.ToVietnam();

        // A shift moves what is there; it never reads "1 tiếng" as the length (rule 7)
        if (shift is not null)
        {
            if (s.StartAt is not { } at) return (s, false);
            if (shift.Kind == ShiftMention.Kind.Extend)
                return (s.End is { } extendedEnd
                    ? s with { End = Put(s.End, extendedEnd.Value.AddMinutes(shift.Minutes), user, turn) }
                    : s with { DurationMinutes = Put(s.DurationMinutes, (s.StayMinutes ?? 0) + shift.Minutes, user, turn) }, true);
            var moved = at.AddMinutes(shift.Kind == ShiftMention.Kind.Earlier ? -shift.Minutes : shift.Minutes);
            s = s with
            {
                Date = Put(s.Date, DateOnly.FromDateTime(moved.DateTime), user, turn),
                Start = Put(s.Start, TimeOnly.FromDateTime(moved.DateTime), user, turn),
                StartNow = false
            };
            if (s.End is { } anchoredEnd)
                s = s with { End = Put(s.End, anchoredEnd.Value.AddMinutes(shift.Kind == ShiftMention.Kind.Earlier ? -shift.Minutes : shift.Minutes), user, turn) };
            return (s, true);
        }

        if (DurationMention.FindFromNow(message, now) is { } fromNow)
            return (s with
            {
                StartNow = true,
                Date = Put(s.Date, DateOnly.FromDateTime(fromNow.Start.ToVietnam().DateTime), user, turn),
                Start = Put(s.Start, TimeOnly.FromDateTime(fromNow.Start.ToVietnam().DateTime), user, turn),
                DurationMinutes = Put(s.DurationMinutes, fromNow.Minutes, user, turn),
                End = null
            }, true);

        var timed = false;
        // A bare clock answers the question just asked: "9h" after "gửi đến mấy giờ?" is the end, not the start (review N1)
        if (asked == AskedSlot.EndOrDuration && DurationMention.FindEnd(message, s.Start?.Value, bare: true) is { } askedEnd)
            return (s with { End = Put(s.End, askedEnd, user, turn), DurationMinutes = null }, true);
        // shortcut: "lúc " lets FindStart read a bare clock with its day and part-of-day rules; a dedicated parser if answers get richer
        var start = DurationMention.FindStart(message, now, s.StartAt)
                    ?? (asked == AskedSlot.Start && DurationMention.FindEnd(message, bare: true) is not null ? DurationMention.FindStart("lúc " + message, now, s.StartAt) : null)
                    ?? ClockStart(message, now, s.Date?.Value);
        if (start is { } st)
        {
            var local = st.ToVietnam();
            // The end anchors a changed start ("đổi sang 18h" keeps "đến 19h"), unless the new start is past that end: then a 23-hour stay
            // would be made up, so the length the user had is kept instead
            if (s.End is not null && s.StartAt is { } oldStart && s.StayMinutes is { } oldStay && local >= oldStart.AddMinutes(oldStay))
                s = s with { DurationMinutes = Put(s.DurationMinutes, oldStay, s.End.Source, s.End.Turn), End = null };
            s = s with
            {
                Date = Put(s.Date, DateOnly.FromDateTime(local.DateTime), user, turn),
                Start = Put(s.Start, TimeOnly.FromDateTime(local.DateTime), user, turn),
                StartNow = false
            };
            timed = true;
        }

        if (DurationMention.HasClockRange(message))
        {
            // "từ 5g đến 9g": the end is the anchor, so a later change of the start keeps 9h
            if (start is { } from && DurationMention.Find(message) is { } rangeMinutes)
                s = s with { End = Put(s.End, TimeOnly.FromDateTime(from.ToVietnam().AddMinutes(rangeMinutes).DateTime), user, turn), DurationMinutes = null };
            return (s, true);
        }

        // ClockMention (the grounding reader) also knows "ra lúc 5 giờ chiều"; an ambiguous "đến 5h" is left to the first reader
        var end = DurationMention.FindEnd(message, s.Start?.Value)
                  ?? (ClockMention.FindEnd(message) is { Ambiguous: false } clockEnd ? TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(clockEnd.Minutes % (24 * 60))) : null);
        if (end is { } endClock)
            return (s with { End = Put(s.End, endClock, user, turn), DurationMinutes = null }, true);

        if (DurationMention.Find(message) is { } minutes)
            return (s with { DurationMinutes = Put(s.DurationMinutes, minutes, user, turn), End = null }, true);

        // A day without a clock ("thứ 7 nhé"): FindStart already took the day when a clock came with it
        if (start is null && DayMention.Find(message, now) is { } day)
        {
            var date = day.Date;
            if (day.TodayIfNotPast && s.Start is { } clock && new DateTimeOffset(date.ToDateTime(clock.Value), vn.Offset) <= vn) date = date.AddDays(7);
            s = s with { Date = Put(s.Date, date, user, turn) };
            timed = true;
        }
        return (s, timed);
    }

    /// <summary>
    /// A start clock only ClockMention reads ("3 giờ chiều", "tối 8h", "15h"), on the day named, else the slot's day, else the next time
    /// that clock comes round. An ambiguous one ("3 giờ") is not written: the repair asks back sáng/chiều.
    /// </summary>
    private static DateTimeOffset? ClockStart(string message, DateTimeOffset now, DateOnly? slotDate)
    {
        if (ClockMention.Find(message) is not { Ambiguous: false } clock) return null;
        var vn = now.ToVietnam();
        var named = DayMention.Find(message, now)?.Date;
        var day = named ?? slotDate ?? DateOnly.FromDateTime(vn.DateTime);
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue).AddMinutes(clock.Minutes), vn.Offset);
        return named is null && start < vn ? start.AddDays(1) : start;
    }

    private static TaskSlots ApplyMonthly(TaskSlots s, string message, int turn)
    {
        if (MonthMention.FindLength(message) is { } months) s = s with { Months = Put(s.Months, months, SlotSource.User, turn) };
        if (GetMonthlyPassQuoteTool.PlanType(message) is { } plan) s = s with { PlanType = Put(s.PlanType, plan, SlotSource.User, turn) };
        return s;
    }

    private static TaskSlots ApplyLot(TaskSlots s, string message, string folded, IReadOnlyList<ParkingLotInfo> lots, AskedSlot asked, int turn, GeoPoint? location)
    {
        if (BookingPhrases.MentionsPreviousLot(message))
            return s.PreviousLotIds is [.., var back] && lots.FirstOrDefault(l => l.Id == back) is { } previous ? WithLot(s, previous, turn) : s;

        // The open "which lot" question: a name among the candidates, or "cái đầu"
        if (asked == AskedSlot.Lot && s.LotCandidates.Count > 0)
        {
            var candidates = s.LotCandidates.Select(id => lots.FirstOrDefault(l => l.Id == id)).OfType<ParkingLotInfo>().ToList();
            // "nhiều tầng" is too little to name a lot among all of them, but enough among the few just offered
            var said = LotNameMatcher.Tokens(message).ToHashSet();
            var partial = candidates.Where(l => LotNameMatcher.Distinctive(l.Name).Any(t => t.Length > 1 && said.Contains(t))).ToList();
            var chosen = FirstChoiceRegex.IsMatch(folded) ? candidates.FirstOrDefault()
                : LotNameMatcher.FindMentioned(message, candidates) is [var one] ? one
                : partial is [var only] ? only : null;
            if (chosen is not null) return WithLot(s, chosen, turn);
        }

        var mentioned = LotNameMatcher.FindMentioned(message, lots);
        if (mentioned.Count > 0)
        {
            return mentioned switch
            {
                [var lot] => WithLot(s, lot, turn),
                { Count: > 1 } several => s with { LotCandidates = several.Select(l => l.Id).ToList(), Asked = AskedSlot.Lot },
                _ => s
            };
        }

        if (s.Flow == TaskFlow.Reservation || BookingPhrases.BookingRegex.IsMatch(folded))
        {
            var origin = Landmarks.Find(message)?.Point
                ?? (location is { } gps && NearestLotRegex.IsMatch(folded) ? gps : null);
            if (origin is not null)
            {
                var pool = lots.Where(l => l.IsOpenNow && !l.SpotsUnknown && l.AvailableSpots > 0).ToList();
                if (pool.Count == 0) pool = lots.Where(l => l.IsOpenNow).ToList();
                var nearest = pool.MinBy(l => GeoMath.DistanceKm(origin.Latitude, origin.Longitude, l.Latitude, l.Longitude));
                if (nearest is not null) return WithLot(s, nearest, turn);
            }
        }

        return s;   // no lot, or one that does not exist ("bãi xe ngoài trời Z"): the settled lot stays
    }

    private static TaskSlots WithLot(TaskSlots s, ParkingLotInfo lot, int turn)
    {
        var previous = s.PreviousLotIds.Where(id => id != lot.Id).ToList();
        if (s.LotId is { } old && old.Value != lot.Id) previous = [.. previous.Where(id => id != old.Value), old.Value];
        return s with
        {
            LotId = Put(s.LotId, lot.Id, SlotSource.User, turn),
            LotName = lot.Name,
            LotCandidates = [],
            PreviousLotIds = previous.TakeLast(MaxPreviousLots).ToList()
        };
    }

    private static TaskSlots ApplyVehicle(TaskSlots s, string message, string folded, IReadOnlyList<VehicleInfo>? vehicles, AskedSlot asked, int turn)
    {
        VehicleInfo? Registered(string? plate) => vehicles?.FirstOrDefault(v => PlateNumber.AreEqual(v.PlateNumber, plate));
        TaskSlots Chosen(string plate, bool verified) =>
            s with { Plate = Put(s.Plate, plate, SlotSource.User, turn), PlateVerified = verified, PlateCandidates = [], Electric = null };
        TaskSlots Ask(IEnumerable<VehicleInfo> among) => s with { PlateCandidates = among.Select(v => v.PlateNumber).ToList(), Asked = AskedSlot.Vehicle };

        if (PlateNumber.FindIn(message).LastOrDefault() is { } typed)
        {
            if (Registered(typed) is { } registered) return Chosen(registered.PlateNumber, true);
            // One character off a registered car: asked back, never swapped in (plan 27/11)
            if (vehicles?.Where(v => TextSearch.EditDistance(PlateNumber.Normalize(v.PlateNumber), PlateNumber.Normalize(typed)) == 1).ToList() is [var near])
                return Ask([near]);
            return Chosen(typed, false);   // not registered: kept as typed, the tool says so (N-01)
        }

        if (s is { Flow: TaskFlow.Reservation, DraftId: not null, PlateVerified: true, Plate: { } current }
            && vehicles is not null && NamesOtherVehicle(folded))
        {
            var otherVehicles = vehicles.Where(v => !PlateNumber.AreEqual(v.PlateNumber, current.Value)).ToList();
            return otherVehicles is [var only] ? Chosen(only.PlateNumber, true) : Ask(otherVehicles);
        }

        if (asked == AskedSlot.Vehicle && s.PlateCandidates.Count > 0 && VehicleOrdinalRegex.Matches(folded) is { Count: > 0 } ordinals)
        {
            var ordinal = ordinals[0];
            if (ordinals.Count != 1 || ordinal.Groups["negated"].Success) return s with { Asked = AskedSlot.Vehicle };
            var positionText = ordinal.Groups["position"].Value;
            var position = positionText switch
            {
                "nhat" => 1,
                "bon" => 4,
                _ => int.TryParse(positionText, out var number) ? number : Array.IndexOf(VehicleOrdinalWords, positionText)
            };

            // Position refers to the options already shown, even if the backend now lists them in another order.
            if (position > 0 && position <= s.PlateCandidates.Count && Registered(s.PlateCandidates[position - 1]) is { } selected)
                return Chosen(selected.PlateNumber, true);
            return s with { Asked = AskedSlot.Vehicle };
        }

        if (asked == AskedSlot.Vehicle && s.PlateCandidates.Count > 0 && VehiclePlatePrefixRegex.Matches(folded) is { Count: > 0 } prefixes)
        {
            var platePrefix = prefixes[0];
            if (prefixes.Count != 1 || !folded.AsSpan(platePrefix.Index + platePrefix.Length).Trim().IsEmpty
                || (platePrefix.Index > 0 && (s.LotId is not { Source: SlotSource.User } lot || lot.Turn != turn)))
                return s with { Asked = AskedSlot.Vehicle };

            var prefix = PlateNumber.Normalize(platePrefix.Groups["prefix"].Value);
            var matches = s.PlateCandidates.Where(p => PlateNumber.Normalize(p).StartsWith(prefix, StringComparison.Ordinal))
                .Select(Registered).OfType<VehicleInfo>().ToList();
            return matches is [var only] ? Chosen(only.PlateNumber, true) : s with { Asked = AskedSlot.Vehicle };
        }

        if (asked == AskedSlot.Vehicle && s.PlateCandidates is [var offered] && YesRegex.IsMatch(Regex.Replace(folded, @"[^\w\s]+", " ").Trim()))
            return Chosen(offered, Registered(offered) is not null);

        if (vehicles is null) return s;
        var pool = asked == AskedSlot.Vehicle && s.PlateCandidates.Count > 0
            ? vehicles.Where(v => s.PlateCandidates.Any(p => PlateNumber.AreEqual(p, v.PlateNumber))).ToList()
            : vehicles;
        if (BookingPhrases.NamedVehicles(message, pool) is { Count: > 0 } named)
            return named is [var only] ? Chosen(only.PlateNumber, true) : Ask(named);

        if (BookingPhrases.ElectricMention(message) is { } electric)
        {
            var sameFuel = pool.Where(v => v.IsElectric == electric).ToList();
            return sameFuel switch
            {
                [var only] => Chosen(only.PlateNumber, true),
                { Count: > 1 } => Ask(sameFuel) with { Electric = electric },
                _ => s with { Electric = electric }
            };
        }
        return s;
    }

    /// <summary>The slots after a tool of the turn ran: what the model filled (kept as Model), the main draft's id, the question asked.</summary>
    /// <param name="plateVerified">The repair matched the plate with a registered vehicle.</param>
    /// <param name="lots">The lot list, for the lot's name; null skips it.</param>
    /// <param name="vehicles">The user's vehicles; one registered car picked by the server is a Backend value (review S3, N4).</param>
    public static TaskSlots FromToolResult(TaskSlots s, LlmToolCall call, ToolResult result, bool plateVerified,
        IReadOnlyList<ParkingLotInfo>? lots = null, IReadOnlyList<VehicleInfo>? vehicles = null)
    {
        const SlotSource model = SlotSource.Model;
        var turn = s.Turn;
        var args = new ToolArguments(call.Arguments);
        switch (call.Name)
        {
            case "prepare_reservation" when result.PendingAction is { Reservation: { } r } pending:
                if (s.SideDraft) return s;
                s = s with { Flow = TaskFlow.Reservation, LotId = Put(s.LotId, r.LotId, model, turn), DraftId = pending.Id, BlockedBy = null };
                if (s.LotId?.Value == r.LotId && lots?.FirstOrDefault(l => l.Id == r.LotId) is { } lot) s = s with { LotName = lot.Name };
                if (s.Plate is null || s.Plate.Source == model || PlateNumber.AreEqual(s.Plate.Value, r.PlateNumber))
                {
                    var onlyCar = vehicles is [var single] && PlateNumber.AreEqual(single.PlateNumber, r.PlateNumber);
                    var source = PlateNumber.AreEqual(s.Plate?.Value, r.PlateNumber) && s.Plate!.Source > model ? s.Plate.Source
                        : onlyCar ? SlotSource.Backend : model;
                    s = s with { Plate = new Slot<string>(r.PlateNumber, source, turn), PlateVerified = plateVerified || onlyCar || s.PlateVerified };
                }
                return s;
            case "prepare_reservation" when !result.Success:
                return s.SideDraft ? s : WithQuestion(s, result);
            case "prepare_monthly_pass" or "get_monthly_pass_quote":
                if (args.GetInt("lot_id") is { } passLot) s = s with { LotId = Put(s.LotId, passLot, model, turn) };
                if (args.GetInt("months") is { } months) s = s with { Months = Put(s.Months, months, model, turn) };
                if (GetMonthlyPassQuoteTool.PlanType(args.GetString("plan_type")) is { } plan) s = s with { PlanType = Put(s.PlanType, plan, model, turn) };
                s = s with { Flow = TaskFlow.MonthlyPass };
                if (result.PendingAction is { } passDraft) return s with { DraftId = passDraft.Id, BlockedBy = null };
                return result.ErrorCode switch
                {
                    GetMonthlyPassQuoteTool.PlanTypeNeeded => s with { Asked = AskedSlot.PlanType },
                    "MISSING_MONTHS" => s with { Asked = AskedSlot.Months },
                    _ => s
                };
            case "prepare_cancellation" when result.PendingAction is { } cancelDraft:
                return s with { Flow = TaskFlow.Cancellation, DraftId = cancelDraft.Id };
            case "search_nearby_parking_lots" when s is { Flow: TaskFlow.Reservation, LotId: null } && result.Success:
                if (result.ToModelPayload()["data"]?["lots"] is JsonArray found && found.Count == 1
                    && found[0]?["lot_id"] is JsonValue lv && lv.TryGetValue<int>(out var foundLotId))
                {
                    var name = lots?.FirstOrDefault(l => l.Id == foundLotId)?.Name ?? s.LotName;
                    return s with { LotId = Put(s.LotId, foundLotId, model, turn), LotName = name };
                }
                return s;
            default:
                return s;
        }
    }

    private static TaskSlots WithQuestion(TaskSlots s, ToolResult result)
    {
        var data = result.ToModelPayload()["data"];
        var text = TextSearch.Fold(result.ErrorMessage);
        return result.ErrorCode switch
        {
            ToolCallRepair.AmbiguousLot when data?["candidates"] is JsonArray lots => s with
            {
                Asked = AskedSlot.Lot,
                LotCandidates = lots.Select(c => c?["lot_id"] is JsonValue v && v.TryGetValue<int>(out var id) ? id : (int?)null).OfType<int>().ToList()
            },
            ToolCallRepair.VehicleChoiceNeeded when data?["vehicles"] is JsonArray cars => s with
            {
                Asked = AskedSlot.Vehicle,
                PlateCandidates = cars.Select(c => c?["plate_number"]?.GetValue<string>()).OfType<string>().ToList()
            },
            ToolCallRepair.PlateDidYouMean when DidYouMeanPlateRegex.Match(result.ErrorMessage ?? "") is { Success: true } m => s with
            {
                Asked = AskedSlot.Vehicle,
                PlateCandidates = [m.Groups["plate"].Value]
            },
            _ when AsksEndRegex.IsMatch(text) => s with { Asked = AskedSlot.EndOrDuration },
            _ when AsksStartRegex.IsMatch(text) => s with { Asked = AskedSlot.Start },
            _ when AsksLotRegex.IsMatch(text) => s with { Asked = AskedSlot.Lot },
            _ => s
        };
    }

    /// <summary>The slots after the user tapped Confirm/Cancel on a draft (design 4.3, "Chuyển luồng / xoá").</summary>
    /// <param name="errorCode">The Backend's refusal code when the confirmed draft failed; null on success or cancel.</param>
    public static TaskSlots Resolved(TaskSlots s, string actionId, bool confirm, bool success, string? errorCode)
    {
        if (actionId != s.DraftId) return s;   // a side draft never clears the main one (N3)
        if (!confirm || success) return new TaskSlots { Turn = s.Turn };
        return errorCode is PendingActionExecutor.PolicyNotAccepted or PendingActionExecutor.ActiveReservationExists
            ? s with { BlockedBy = errorCode }   // the draft is kept under the same id, so DraftId still points at it
            : s;
    }

    /// <summary>Where a prepare_reservation call the repair produced differs from the slots (shadow mode, design step 2).</summary>
    /// <returns>One "field args=… slots=…" entry per difference; plates are masked. Empty when they agree or for a side draft.</returns>
    public static IReadOnlyList<string> Differences(TaskSlots s, LlmToolCall call)
    {
        if (call.Name != "prepare_reservation" || s.SideDraft) return [];
        var args = new ToolArguments(call.Arguments);
        var diffs = new List<string>();
        void Compare(string field, string? fromArgs, string? fromSlots)
        {
            if (fromArgs != fromSlots) diffs.Add($"{field} args={fromArgs ?? "-"} slots={fromSlots ?? "-"}");
        }

        Compare("lot_id", args.GetInt("lot_id")?.ToString(), s.LotId?.Value.ToString());
        var plate = args.GetString("plate_number");
        if (!PlateNumber.AreEqual(plate, s.Plate?.Value) && (plate is not null || s.Plate is not null))
            diffs.Add($"plate args={Mask(plate)} slots={Mask(s.Plate?.Value)}");
        Compare("start_time", args.GetDateTime("start_time")?.ToVietnam().ToString("yyyy-MM-dd'T'HH:mm"), s.StartAt?.ToString("yyyy-MM-dd'T'HH:mm"));
        Compare("duration_minutes", args.GetInt("duration_minutes")?.ToString(), s.StayMinutes?.ToString());
        return diffs;
    }

    /// <summary>One log line of the slots, without the user's words or a readable plate (design 5, 8).</summary>
    public static string Describe(TaskSlots s) =>
        $"flow={s.Flow} turn={s.Turn} lot={s.LotId?.Value.ToString() ?? "-"}({s.LotId?.Source}) date={s.Date?.Value:yyyy-MM-dd} start={s.Start?.Value:HH\\:mm}({s.Start?.Source}) " +
        $"dur={s.DurationMinutes?.Value.ToString() ?? "-"} end={s.End?.Value:HH\\:mm} plate={Mask(s.Plate?.Value)}({s.Plate?.Source}{(s.PlateVerified ? ",verified" : "")}) " +
        $"months={s.Months?.Value.ToString() ?? "-"} plan={s.PlanType?.Value ?? "-"} asked={s.Asked} draft={s.DraftId ?? "-"} blocked={s.BlockedBy ?? "-"}";

    /// <summary>"51G-777.02" → "***02": enough to tell two cars apart in a log, not to read the plate.</summary>
    private static string Mask(string? plate) => plate is null ? "-" : PlateNumber.Normalize(plate) is { Length: > 2 } n ? $"***{n[^2..]}" : "***";

    /// <summary>Writes when nothing is there, the source is trusted more, or the same source said it again (design 4.3, rule 1).</summary>
    private static Slot<T> Put<T>(Slot<T>? old, T value, SlotSource source, int turn) =>
        old is null || source > old.Source || (source == old.Source && turn >= old.Turn) ? new Slot<T>(value, source, turn) : old;
}
