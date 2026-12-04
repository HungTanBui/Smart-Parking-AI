using System.Text.Json.Nodes;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

public class SlotUpdaterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.FromHours(7));

    private static ParkingLotInfo Lot(int id, string name) =>
        new(id, $"lot-{id}", name, $"{id} Đường Test", 10.77, 106.70, 100, 40, 20_000, 50_000, "24/7", true, false, true, false);

    private static readonly IReadOnlyList<ParkingLotInfo> Lots =
    [
        Lot(1, "Bãi xe nhiều tầng A"),
        Lot(2, "QA Lot A 11020926"),
        Lot(3, "Bãi xe ngoài trời B"),
        Lot(4, "Bãi đỗ Công viên Tao Đàn")
    ];

    private static readonly IReadOnlyList<VehicleInfo> Vehicles =
    [
        new("51G-777.02", "Car", "Toyota", "Vios", "Trắng", false),
        new("30A-678.90", "Car", "VinFast", "VF8", "Đen", true),
        new("51A-123.45", "Car", "Honda", "City", "Bạc", false),
        new("29B-111.22", "Car", "Toyota", "Camry", "Đen", false)
    ];

    private static Slot<T> U<T>(T v, int turn = 1) => new(v, SlotSource.User, turn);
    private static Slot<T> M<T>(T v, int turn = 1) => new(v, SlotSource.Model, turn);
    private static Slot<T> B<T>(T v, int turn = 1) => new(v, SlotSource.Backend, turn);

    private static readonly TaskSlots Base = new()
    {
        Flow = TaskFlow.Reservation,
        Turn = 1,
        LotId = U(1),
        LotName = "Bãi xe nhiều tầng A",
        Plate = U("51G-777.02"),
        PlateVerified = true,
        Date = U(new DateOnly(2026, 12, 4)),
        Start = U(new TimeOnly(17, 0)),
        DurationMinutes = U(120),
        DraftId = "d1"
    };

    private static TaskSlots Apply(TaskSlots s, string msg, IReadOnlyList<LlmMessage>? history = null) =>
        SlotUpdater.Apply(s, msg, Now, Lots, Vehicles, history);

    private static (LlmToolCall Call, ToolResult Result) PrepareDraft(
        string draftId,
        int lotId,
        string plate,
        DateTimeOffset? start = null,
        int durationMinutes = 120)
    {
        var pending = new PendingAction(
            Id: draftId,
            Kind: PendingActionKind.CreateReservation,
            UserId: "u",
            Summary: "s",
            ExpiresAt: Now.AddMinutes(10),
            Reservation: new ReservationRequest(
                lotId,
                plate,
                start ?? new DateTimeOffset(2026, 12, 4, 17, 0, 0, TimeSpan.FromHours(7)),
                durationMinutes));
        return (new LlmToolCall("c1", "prepare_reservation", new JsonObject()), ToolResult.AwaitingConfirmation(pending, new { }));
    }

    private static LlmToolCall PrepareCall(
        int lotId = 1,
        string plate = "51G-777.02",
        string startTime = "2026-12-04T17:00",
        int durationMinutes = 120) =>
        new("c1", "prepare_reservation", new JsonObject
        {
            ["lot_id"] = lotId,
            ["plate_number"] = plate,
            ["start_time"] = startTime,
            ["duration_minutes"] = durationMinutes
        });

    [Fact]
    public void Row01_Change_start_clock_keeps_date_duration_lot_and_plate()
    {
        var r = Apply(Base, "đổi sang 19h");

        Assert.Equal(U(new TimeOnly(19, 0), 2), r.Start);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
        Assert.Null(r.End);
        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal("51G-777.02", r.Plate?.Value);
        Assert.Equal(120, r.StayMinutes);
    }

    [Fact]
    public void Row02_Clock_range_sets_start_and_end_and_clears_duration()
    {
        var r = Apply(Base, "từ 5g đến 9g tối");

        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(new TimeOnly(21, 0), r.End?.Value);
        Assert.Null(r.DurationMinutes);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(240, r.StayMinutes);
        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal("51G-777.02", r.Plate?.Value);
    }

    [Fact]
    public void Row03_End_clock_alone_anchors_end_and_clears_duration()
    {
        var r = Apply(Base, "à đến 10h thôi");

        Assert.Equal(new TimeOnly(22, 0), r.End?.Value);
        Assert.Null(r.DurationMinutes);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(300, r.StayMinutes);
        Assert.Equal(1, r.LotId?.Value);
    }

    [Fact]
    public void Row04_Bare_clock_fills_end_only_when_asked_for_end_or_duration()
    {
        var asked = Apply(Base with { Asked = AskedSlot.EndOrDuration }, "9h");

        Assert.Equal(new TimeOnly(21, 0), asked.End?.Value);
        Assert.Equal(new TimeOnly(17, 0), asked.Start?.Value);
        Assert.Null(asked.DurationMinutes);
        Assert.Equal(AskedSlot.None, asked.Asked);

        var unasked = Apply(Base, "9h");

        Assert.Equal(new TimeOnly(17, 0), unasked.Start?.Value);
        Assert.Null(unasked.End);
        Assert.Equal(120, unasked.DurationMinutes?.Value);
    }

    [Fact]
    public void Row05_Duration_sets_duration_and_clears_end()
    {
        var r = Apply(Base, "gửi 3 tiếng");

        Assert.Equal(180, r.DurationMinutes?.Value);
        Assert.Null(r.End);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(1, r.LotId?.Value);
    }

    [Theory]
    [InlineData("lùi 1 tiếng")]
    [InlineData("dời trễ 1 tiếng")]
    public void Row06_Shift_later_moves_start_and_keeps_duration(string message)
    {
        var r = Apply(Base, message);

        Assert.Equal(new TimeOnly(18, 0), r.Start?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
        Assert.Null(r.End);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
    }

    [Fact]
    public void Row06_Shift_later_with_end_anchored_moves_both_start_and_end()
    {
        var endAnchored = Base with { DurationMinutes = null, End = U(new TimeOnly(19, 0)) };

        var r = Apply(endAnchored, "lùi 1 tiếng");

        Assert.Equal(new TimeOnly(18, 0), r.Start?.Value);
        Assert.Equal(new TimeOnly(20, 0), r.End?.Value);
        Assert.Null(r.DurationMinutes);
    }

    [Fact]
    public void Row07_Shift_earlier_moves_start_back_and_keeps_duration()
    {
        var r = Apply(Base, "sớm hơn 30 phút");

        Assert.Equal(new TimeOnly(16, 30), r.Start?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
        Assert.Null(r.End);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
    }

    [Fact]
    public void Row08_Extend_stay_adds_to_duration_or_anchored_end()
    {
        var durExtended = Apply(Base, "kéo dài thêm 1 tiếng");

        Assert.Equal(180, durExtended.DurationMinutes?.Value);
        Assert.Equal(new TimeOnly(17, 0), durExtended.Start?.Value);
        Assert.Null(durExtended.End);

        var endAnchored = Base with { DurationMinutes = null, End = U(new TimeOnly(19, 0)) };
        var endExtended = Apply(endAnchored, "kéo dài thêm 1 tiếng");

        Assert.Equal(new TimeOnly(20, 0), endExtended.End?.Value);
        Assert.Equal(new TimeOnly(17, 0), endExtended.Start?.Value);
        Assert.Null(endExtended.DurationMinutes);
    }

    [Fact]
    public void Row09_Change_day_updates_date_without_side_draft()
    {
        var r = Apply(Base, "mai không được, thứ 7 nhé");

        Assert.Equal(new DateOnly(2026, 12, 5), r.Date?.Value);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
        Assert.False(r.SideDraft);
        Assert.Equal(1, r.LotId?.Value);
    }

    [Fact]
    public void Row10_Switch_vehicle_by_model_or_ask_on_ambiguous_brand()
    {
        var start = Base with { Plate = U("51A-123.45") };

        var resolved = Apply(start, "đổi xe Vios");

        Assert.Equal("51G-777.02", resolved.Plate?.Value);
        Assert.True(resolved.PlateVerified);
        Assert.Empty(resolved.PlateCandidates);
        Assert.Equal(new TimeOnly(17, 0), resolved.Start?.Value);
        Assert.Equal(1, resolved.LotId?.Value);

        var ambiguous = Apply(start, "đổi xe Toyota");

        Assert.Equal("51A-123.45", ambiguous.Plate?.Value);
        Assert.Equivalent(new[] { "51G-777.02", "29B-111.22" }, ambiguous.PlateCandidates);
        Assert.Equal(AskedSlot.Vehicle, ambiguous.Asked);
    }

    [Fact]
    public void Ordinal_vehicle_answer_uses_displayed_order_and_preserves_booking_time()
    {
        var asked = Base with
        {
            Plate = null, PlateVerified = false, DraftId = null, Asked = AskedSlot.Vehicle,
            PlateCandidates = ["51A-123.45", "51G-777.02"]
        };

        var selected = Apply(asked, "xe thứ hai");

        Assert.Equal(U("51G-777.02", 2), selected.Plate);
        Assert.True(selected.PlateVerified);
        Assert.Empty(selected.PlateCandidates);
        Assert.Equal(asked.Date, selected.Date);
        Assert.Equal(asked.Start, selected.Start);
        Assert.Equal(asked.DurationMinutes, selected.DurationMinutes);
    }

    [Theory]
    [InlineData("xe thứ 3 dùng xăng", "51A-123.45", true)]
    [InlineData("xe thứ hai", "51K-999.99", true)]
    [InlineData("xe thứ hai", "51A-123.45", false)]
    [InlineData("không lấy xe thứ hai", "51A-123.45", true)]
    [InlineData("không phải xe thứ hai", "51A-123.45", true)]
    public void Unavailable_ordinal_vehicle_answer_keeps_the_question_open(string message, string secondPlate, bool hasVehicles)
    {
        var asked = Base with
        {
            Plate = null, PlateVerified = false, DraftId = null, Asked = AskedSlot.Vehicle,
            PlateCandidates = ["51G-777.02", secondPlate]
        };

        var result = SlotUpdater.Apply(asked, message, Now, Lots, hasVehicles ? Vehicles : null);

        Assert.Null(result.Plate);
        Assert.Equal(AskedSlot.Vehicle, result.Asked);
        Assert.Equal(asked.Date, result.Date);
    }

    [Fact]
    public void Ordinal_vehicle_answer_allows_an_independent_weekday_and_prefers_an_explicit_plate()
    {
        var asked = Base with
        {
            Plate = null, PlateVerified = false, DraftId = null, Asked = AskedSlot.Vehicle,
            PlateCandidates = ["51A-123.45", "51G-777.02"]
        };

        var result = Apply(asked, "xe thứ hai, xe 30A-678.90, đặt thứ bảy");

        Assert.Equal(U("30A-678.90", 2), result.Plate);
        Assert.Equal(new DateOnly(2026, 12, 5), result.Date?.Value);
    }

    [Fact]
    public void Row11_Unregistered_plate_is_kept_as_user_slot_and_unverified()
    {
        var r = Apply(Base, "xe 51K-999.99");

        Assert.Equal(U("51K-999.99", 2), r.Plate);
        Assert.False(r.PlateVerified);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(1, r.LotId?.Value);
    }

    [Fact]
    public void Row12_Near_miss_plate_asks_did_you_mean_then_yes_confirms()
    {
        var asked = Apply(Base, "51A-123.46");

        Assert.Equal("51G-777.02", asked.Plate?.Value);
        Assert.Equivalent(new[] { "51A-123.45" }, asked.PlateCandidates);
        Assert.Equal(AskedSlot.Vehicle, asked.Asked);

        var confirmed = Apply(asked, "đúng");

        Assert.Equal("51A-123.45", confirmed.Plate?.Value);
        Assert.True(confirmed.PlateVerified);
        Assert.Empty(confirmed.PlateCandidates);
        Assert.Equal(AskedSlot.None, confirmed.Asked);
    }

    [Fact]
    public void Row13_Electric_resolves_single_match_and_petrol_lists_candidates()
    {
        var noPlate = Base with { Plate = null, PlateVerified = false };

        var electric = Apply(noPlate, "xe điện á");

        Assert.Equal("30A-678.90", electric.Plate?.Value);
        Assert.True(electric.PlateVerified);
        Assert.Empty(electric.PlateCandidates);

        var petrol = Apply(noPlate, "xe xăng á");

        Assert.Null(petrol.Plate);
        Assert.Equal(AskedSlot.Vehicle, petrol.Asked);
        Assert.Equivalent(new[] { "51G-777.02", "51A-123.45", "29B-111.22" }, petrol.PlateCandidates);
        Assert.False(petrol.Electric);
    }

    [Fact]
    public void Row14_Switch_lot_updates_lot_and_records_previous()
    {
        var r = Apply(Base, "đổi bãi B");

        Assert.Equal(3, r.LotId?.Value);
        Assert.Equal("Bãi xe ngoài trời B", r.LotName);
        Assert.Equivalent(new[] { 1 }, r.PreviousLotIds);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal("51G-777.02", r.Plate?.Value);
    }

    [Fact]
    public void Row15_Ambiguous_lot_asks_and_resolves_by_distinctive_word_or_first()
    {
        var asked = Apply(Base with { LotId = null }, "bãi A");

        Assert.Null(asked.LotId);
        Assert.Equivalent(new[] { 1, 2 }, asked.LotCandidates);
        Assert.Equal(AskedSlot.Lot, asked.Asked);

        var byName = Apply(asked, "nhiều tầng");

        Assert.Equal(1, byName.LotId?.Value);
        Assert.Empty(byName.LotCandidates);

        var byOrder = Apply(asked, "cái đầu");

        Assert.Equal(asked.LotCandidates[0], byOrder.LotId?.Value);
        Assert.Empty(byOrder.LotCandidates);
    }

    [Fact]
    public void Row16_Unknown_lot_keeps_settled_lot()
    {
        var r = Apply(Base, "bãi xe ngoài trời Z");

        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal("Bãi xe nhiều tầng A", r.LotName);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
    }

    [Fact]
    public void Row17_Return_to_previous_lot_swaps_when_present_or_keeps_when_none()
    {
        var afterB = Apply(Base, "đổi bãi B");
        var back = Apply(afterB, "thôi quay lại bãi lúc nãy");

        Assert.Equal(1, back.LotId?.Value);
        Assert.Equivalent(new[] { 3 }, back.PreviousLotIds);

        var noPrev = Apply(Base, "quay lại bãi lúc nãy");

        Assert.Equal(1, noPrev.LotId?.Value);
        Assert.Empty(noPrev.PreviousLotIds);
    }

    [Fact]
    public void Row18_Side_draft_for_additional_vehicle_preserves_main_slots()
    {
        var r = Apply(Base, "cùng giờ, thêm xe 30A-678.90 nữa");

        Assert.True(r.SideDraft);
        Assert.Equal("51G-777.02", r.Plate?.Value);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal("d1", r.DraftId);
    }

    [Fact]
    public void Row19_Side_draft_for_additional_day_preserves_main_date()
    {
        var r = Apply(Base, "đặt thêm chỗ thứ 7 nữa");

        Assert.True(r.SideDraft);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal("d1", r.DraftId);
    }

    [Fact]
    public void Row20_Side_question_leaves_slots_unchanged_except_turn()
    {
        var r = Apply(Base, "giá bãi B bao nhiêu?");

        Assert.Equal(2, r.Turn);
        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal("51G-777.02", r.Plate?.Value);
        Assert.False(r.SideDraft);
    }

    [Theory]
    [InlineData("thôi khỏi")]
    [InlineData("không đặt nữa")]
    public void Row21_Drop_phrases_reset_slots_preserving_turn(string message)
    {
        var r = Apply(Base, message);

        Assert.Equal(new TaskSlots { Turn = 2 }, r);
        Assert.Equal(TaskFlow.None, r.Flow);
        Assert.Null(r.LotId);
        Assert.Null(r.Plate);
        Assert.Null(r.DraftId);
    }

    [Fact]
    public void Row21_Keep_phrase_does_not_reset_draft()
    {
        var r = Apply(Base, "không huỷ");

        Assert.Equal(TaskFlow.Reservation, r.Flow);
        Assert.Equal(1, r.LotId?.Value);
        Assert.Equal("51G-777.02", r.Plate?.Value);
        Assert.Equal("d1", r.DraftId);
    }

    [Fact]
    public void Row22_From_now_until_morning_sets_start_now_and_duration()
    {
        var r = Apply(new TaskSlots(), "bây giờ đến 6h sáng mai");

        Assert.True(r.StartNow);
        Assert.Equal(new DateOnly(2026, 12, 3), r.Date?.Value);
        Assert.Equal(new TimeOnly(10, 2), r.Start?.Value);
        Assert.Equal(1198, r.DurationMinutes?.Value);
        Assert.Null(r.End);
        Assert.Equal(TaskFlow.Reservation, r.Flow);
    }

    [Fact]
    public void Row23_Monthly_pass_accumulates_lot_months_and_plan_type()
    {
        var s1 = Apply(new TaskSlots(), "đăng ký vé tháng bãi xe nhiều tầng A 3 tháng");

        Assert.Equal(TaskFlow.MonthlyPass, s1.Flow);
        Assert.Equal(1, s1.LotId?.Value);
        Assert.Equal(3, s1.Months?.Value);

        var s2 = Apply(s1, "gói cố định");

        Assert.Equal("Fixed", s2.PlanType?.Value);
        Assert.Equal(3, s2.Months?.Value);
        Assert.Equal(1, s2.LotId?.Value);

        var s3 = Apply(s2, "à 6 tháng");

        Assert.Equal(6, s3.Months?.Value);
        Assert.Equal("Fixed", s3.PlanType?.Value);
        Assert.Equal(1, s3.LotId?.Value);
    }

    [Fact]
    public void Row24_Flow_switch_carries_user_and_backend_slots_but_drops_model_plate()
    {
        var withBackendPlate = Apply(Base with { Plate = B("51G-777.02") }, "đăng ký vé tháng 3 tháng");

        Assert.Equal(TaskFlow.MonthlyPass, withBackendPlate.Flow);
        Assert.Equal(U(1), withBackendPlate.LotId);
        Assert.Equal(B("51G-777.02"), withBackendPlate.Plate);
        Assert.Equal(3, withBackendPlate.Months?.Value);
        Assert.Null(withBackendPlate.Start);
        Assert.Null(withBackendPlate.Date);
        Assert.Null(withBackendPlate.DurationMinutes);
        Assert.Null(withBackendPlate.DraftId);

        var withModelPlate = Apply(Base with { Plate = M("51G-777.02") }, "đăng ký vé tháng 3 tháng");

        Assert.Equal(TaskFlow.MonthlyPass, withModelPlate.Flow);
        Assert.Equal(U(1), withModelPlate.LotId);
        Assert.Null(withModelPlate.Plate);
        Assert.False(withModelPlate.PlateVerified);
    }

    [Fact]
    public void Row25_Cancellation_sets_reservation_id_only_when_seen_in_history()
    {
        var seen = Apply(new TaskSlots(), "huỷ đặt chỗ #123", [LlmMessage.User("huỷ đặt chỗ #123")]);

        Assert.Equal(TaskFlow.Cancellation, seen.Flow);
        Assert.Equal(123, seen.ReservationId?.Value);

        var unseen = Apply(new TaskSlots(), "huỷ đặt chỗ #123", []);

        Assert.Equal(TaskFlow.Cancellation, unseen.Flow);
        Assert.Null(unseen.ReservationId);
    }

    [Fact]
    public void Row26_Side_question_about_monthly_pass_does_not_switch_flow()
    {
        var r = Apply(Base, "vé tháng của mình còn hạn không");

        Assert.Equal(TaskFlow.Reservation, r.Flow);
        Assert.Equal(new TimeOnly(17, 0), r.Start?.Value);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
        Assert.Equal(120, r.DurationMinutes?.Value);
    }

    [Fact]
    public void Row27_FromToolResult_respects_user_over_model_and_updates_model_on_later_turn()
    {
        var (call2, res2) = PrepareDraft("d2", 2, "51G-777.02");

        var onBase = SlotUpdater.FromToolResult(Base, call2, res2, plateVerified: true, Lots, Vehicles);
        Assert.Equal(U(1), onBase.LotId);
        Assert.Equal("d2", onBase.DraftId);

        var s1 = SlotUpdater.FromToolResult(new TaskSlots { Turn = 1 }, call2, res2, plateVerified: true, Lots, Vehicles);
        Assert.Equal(M(2, 1), s1.LotId);
        Assert.Equal("d2", s1.DraftId);

        var (call4, res4) = PrepareDraft("d3", 4, "51G-777.02");
        var s2 = SlotUpdater.FromToolResult(s1 with { Turn = 2 }, call4, res4, plateVerified: true, Lots, Vehicles);
        Assert.Equal(M(4, 2), s2.LotId);
        Assert.Equal("d3", s2.DraftId);
    }

    [Fact]
    public void Row28_FromToolResult_marks_single_vehicle_as_backend_and_multiple_as_model()
    {
        var (call, res) = PrepareDraft("d2", 1, "51G-777.02");

        var single = SlotUpdater.FromToolResult(new TaskSlots { Turn = 1 }, call, res, plateVerified: false, Lots, [Vehicles[0]]);
        Assert.Equal(B("51G-777.02", 1), single.Plate);
        Assert.True(single.PlateVerified);

        var multiple = SlotUpdater.FromToolResult(new TaskSlots { Turn = 1 }, call, res, plateVerified: false, Lots, [Vehicles[0], Vehicles[1]]);
        Assert.Equal(M("51G-777.02", 1), multiple.Plate);
        Assert.False(multiple.PlateVerified);
    }

    [Fact]
    public void Row29_FromToolResult_leaves_main_slots_untouched_during_side_draft()
    {
        var (call, res) = PrepareDraft("d2", 3, "30A-678.90");

        var r = SlotUpdater.FromToolResult(Base with { SideDraft = true }, call, res, plateVerified: true, Lots, Vehicles);

        Assert.Equal("d1", r.DraftId);
        Assert.Equal("51G-777.02", r.Plate?.Value);
        Assert.Equal(1, r.LotId?.Value);
    }

    [Fact]
    public void Row30_FromToolResult_errors_set_asked_and_next_apply_clears_it()
    {
        var call = new LlmToolCall("c1", "prepare_reservation", new JsonObject());

        var rEnd = SlotUpdater.FromToolResult(Base, call,
            ToolResult.Error("MISSING_FIELDS", "bạn muốn gửi đến mấy giờ (hoặc trong bao lâu)?"), false, Lots, Vehicles);
        Assert.Equal(AskedSlot.EndOrDuration, rEnd.Asked);

        var rStart = SlotUpdater.FromToolResult(Base, call,
            ToolResult.Error("MISSING_FIELDS", "bạn muốn gửi từ mấy giờ đến mấy giờ?"), false, Lots, Vehicles);
        Assert.Equal(AskedSlot.Start, rStart.Asked);

        var ambigResult = new ToolResult
        {
            Success = false,
            ErrorCode = ToolCallRepair.AmbiguousLot,
            ErrorMessage = "Bạn muốn bãi nào?",
            Data = new { candidates = new[] { new { lot_id = 1 }, new { lot_id = 2 } } }
        };
        var rLot = SlotUpdater.FromToolResult(Base, call, ambigResult, false, Lots, Vehicles);
        Assert.Equal(AskedSlot.Lot, rLot.Asked);
        Assert.Equivalent(new[] { 1, 2 }, rLot.LotCandidates);

        var rPlate = SlotUpdater.FromToolResult(Base, call,
            ToolResult.Error(ToolCallRepair.PlateDidYouMean, "biển số bạn nhập chưa có trong danh sách xe. Ý bạn là **51A-123.45**?"),
            false, Lots, Vehicles);
        Assert.Equal(AskedSlot.Vehicle, rPlate.Asked);
        Assert.Equivalent(new[] { "51A-123.45" }, rPlate.PlateCandidates);

        var cleared = Apply(rEnd, "cảm ơn");
        Assert.Equal(AskedSlot.None, cleared.Asked);
    }

    [Fact]
    public void Row31_Resolved_clears_matching_draft_or_records_block()
    {
        var confirmed = SlotUpdater.Resolved(Base, "d1", confirm: true, success: true, null);
        Assert.Equal(new TaskSlots { Turn = 1 }, confirmed);
        Assert.Equal(TaskFlow.None, confirmed.Flow);

        var other = SlotUpdater.Resolved(Base, "other", confirm: true, success: true, null);
        Assert.Same(Base, other);

        var cancelled = SlotUpdater.Resolved(Base, "d1", confirm: false, success: false, null);
        Assert.Equal(new TaskSlots { Turn = 1 }, cancelled);

        var blocked = SlotUpdater.Resolved(Base, "d1", confirm: true, success: false, PendingActionExecutor.PolicyNotAccepted);
        Assert.Equal("POLICY_NOT_ACCEPTED", blocked.BlockedBy);
        Assert.Equal("d1", blocked.DraftId);
        Assert.Equal(U(1), blocked.LotId);
    }

    [Fact]
    public void Row32_Apply_does_not_mutate_input_slots()
    {
        var before = Base;

        var after = Apply(before, "đổi sang 19h");

        Assert.Equal(new TimeOnly(17, 0), before.Start?.Value);
        Assert.Equal(1, before.Turn);
        Assert.Equal(new TimeOnly(19, 0), after.Start?.Value);
    }

    [Fact]
    public void Row33_Differences_reports_mismatches_masks_plates_and_skips_side_draft()
    {
        Assert.Empty(SlotUpdater.Differences(Base, PrepareCall()));

        var timeDiffs = SlotUpdater.Differences(Base, PrepareCall(startTime: "2026-12-04T18:00"));
        var timeEntry = Assert.Single(timeDiffs);
        Assert.Contains("start_time", timeEntry);
        Assert.Contains("2026-12-04T18:00", timeEntry);
        Assert.Contains("2026-12-04T17:00", timeEntry);

        var plateDiffs = SlotUpdater.Differences(Base, PrepareCall(plate: "51A-123.45"));
        var plateEntry = Assert.Single(plateDiffs);
        Assert.Contains("plate", plateEntry);
        Assert.All(plateDiffs, entry => Assert.DoesNotContain("777", entry));

        Assert.Empty(SlotUpdater.Differences(Base with { SideDraft = true }, PrepareCall(startTime: "2026-12-04T18:00")));
    }

    [Fact]
    public void A_start_moved_past_the_anchored_end_keeps_the_stay_length_instead_of_making_it_overnight()
    {
        var endAnchored = Base with { DurationMinutes = null, End = U(new TimeOnly(19, 0)) };

        var earlier = Apply(endAnchored, "đổi sang 18h");
        var later = Apply(endAnchored, "đổi sang 8h tối");

        Assert.Equal(new TimeOnly(19, 0), earlier.End?.Value);
        Assert.Equal(60, earlier.StayMinutes);
        Assert.Equal(new TimeOnly(20, 0), later.Start?.Value);
        Assert.Null(later.End);
        Assert.Equal(120, later.StayMinutes);
    }

    [Fact]
    public void A_side_question_fills_only_a_lot_nothing_has_settled()
    {
        var fresh = Apply(new TaskSlots(), "bãi xe ngoài trời B còn chỗ không");
        var settled = Apply(Base, "bãi xe ngoài trời B còn chỗ không");

        Assert.Equal(3, fresh.LotId?.Value);
        Assert.Equal(TaskFlow.None, fresh.Flow);
        Assert.Equal(1, settled.LotId?.Value);
    }

    [Theory]
    [InlineData("đổi sang 3 giờ chiều", 15, 0)]
    [InlineData("tối 8h nhé", 20, 0)]
    [InlineData("15h30", 15, 30)]
    public void A_clock_only_ClockMention_reads_still_sets_the_start(string message, int hour, int minute)
    {
        var r = Apply(Base, message);

        Assert.Equal(new TimeOnly(hour, minute), r.Start?.Value);
        Assert.Equal(new DateOnly(2026, 12, 4), r.Date?.Value);
    }

    [Fact]
    public void An_ambiguous_clock_is_not_written_and_an_end_ClockMention_reads_is()
    {
        Assert.Equal(new TimeOnly(17, 0), Apply(Base, "3 giờ").Start?.Value);
        Assert.Equal(new TimeOnly(21, 0), Apply(Base, "ra lúc 9 giờ tối").End?.Value);
    }

    [Fact]
    public void Row34_Describe_masks_plate_number()
    {
        var desc = SlotUpdater.Describe(Base);

        Assert.DoesNotContain("51G", desc);
        Assert.DoesNotContain("777", desc);
    }

    [Fact]
    public void Booking_turn_with_near_landmark_ev_and_from_now_fills_lot_plate_and_time()
    {
        var farLot = Lot(1, "Bãi xe nhiều tầng A") with { Latitude = 10.77, Longitude = 106.66 };
        var nearFTown = Lot(5, "Bãi xe ngoài trời D") with { Latitude = 10.84, Longitude = 106.79 };
        var lateNight = new DateTimeOffset(2026, 12, 4, 1, 28, 0, TimeSpan.FromHours(7));
        var started = new TaskSlots { Flow = TaskFlow.Reservation, Turn = 1, Asked = AskedSlot.Vehicle };

        var updated = SlotUpdater.Apply(started, "bãi gần fpt software f town 1, xe điện của tôi, từ bây giờ đến 6h sáng",
            lateNight, [farLot, nearFTown], Vehicles);

        Assert.Equal(5, updated.LotId?.Value);
        Assert.Equal("30A-678.90", updated.Plate?.Value);
        Assert.True(updated.PlateVerified);
        Assert.True(updated.StartNow);
        Assert.Equal(new TimeOnly(1, 30), updated.Start?.Value);
        Assert.Equal(270, updated.DurationMinutes?.Value);
    }

    [Fact]
    public void Booking_turn_with_nearest_lot_and_gps_fills_lot_while_non_booking_keeps_side_browse()
    {
        var farLot = Lot(1, "Bãi xe nhiều tầng A") with { Latitude = 10.77, Longitude = 106.66 };
        var nearLot = Lot(5, "Bãi xe ngoài trời D") with { Latitude = 10.80, Longitude = 106.72 };
        var gps = new SmartParking.Assistant.Domain.ValueObjects.GeoPoint(10.805, 106.725);
        var started = new TaskSlots { Flow = TaskFlow.Reservation, Turn = 2 };

        var booking = SlotUpdater.Apply(started, "bãi gần nhất", Now, [farLot, nearLot], Vehicles, location: gps);
        var browse = SlotUpdater.Apply(new TaskSlots(), "bãi gần fpt software f town 1", Now, [farLot, nearLot], Vehicles, location: gps);

        Assert.Equal(5, booking.LotId?.Value);
        Assert.Equal(TaskFlow.Reservation, booking.Flow);
        Assert.Equal(TaskFlow.None, browse.Flow);
        Assert.Null(browse.LotId);
    }
}
