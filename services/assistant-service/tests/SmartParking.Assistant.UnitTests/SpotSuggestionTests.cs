using Microsoft.Extensions.Logging.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Domain.Enums;

namespace SmartParking.Assistant.UnitTests;

/// <summary>"Chỗ tối ưu (AI)": the server picks a real free slot for the user's vehicle.</summary>
public class SpotSuggestionTests
{
    private static readonly ParkingLotInfo LotA = new(100_000, "bai-xe-nguyen-hue", "Bãi xe nhiều tầng A", "332 Tô Hiến Thành", 10.77, 106.66,
        401, 74, 30000, 50000, "24/7", true, false, true, true) { VehicleTypes = [VehicleCategories.Car] };

    private static readonly VehicleInfo PetrolCar = new("51K-123.45", VehicleCategories.Car, "Toyota", "Vios", "Trắng", false);
    private static readonly VehicleInfo ElectricCar = new("30A-999.99", VehicleCategories.Car, "VinFast", "VF8", "Xanh", true);
    private static readonly VehicleInfo Motorbike = new("59X-000.00", VehicleCategories.Motorbike, "Honda", "Vision", "Đen", false);

    private static LotSlot Slot(string code, int floor, LotSlotType type = LotSlotType.Standard, bool free = true, bool nearElevator = false) =>
        new(code, floor, floor == 0 ? "Tầng G" : $"Tầng {floor}", $"Khu {code[2]}", int.Parse(code[3..]), type, free, nearElevator);

    [Fact]
    public void Suggestion_skips_empty_price_note_segments()
    {
        var lot = LotA with { PriceNote = "; 20.000đ/giờ; ; miễn phí 15 phút; " };

        var answer = SpotSuggestion.Choose(lot, [PetrolCar], [Slot("G-A01", 0)]);

        Assert.Equal("G-A01", answer.Action?.SlotCode);
        Assert.Contains("**Giá gửi xe:**\n- 20.000đ/giờ\n- Miễn phí 15 phút\n", answer.Reply);
        Assert.DoesNotContain("\n- \n", answer.Reply);
    }

    [Fact]
    public void An_office_lot_picks_a_free_standard_slot_near_the_elevator_on_the_lowest_floor()
    {
        // Arrange: lot C sits under the SPACEIN Tower offices
        IReadOnlyList<LotSlot> slots =
        [
            Slot("1-A01", 1, nearElevator: true),
            Slot("G-B05", 0),
            Slot("G-D10", 0, nearElevator: true),
            Slot("G-D02", 0, free: false, nearElevator: true),
            Slot("G-A01", 0, LotSlotType.Vip, nearElevator: true)
        ];

        // Act
        var answer = SpotSuggestion.Choose(LotC, [PetrolCar], slots);

        // Assert
        Assert.Equal("G-D10", answer.Action?.SlotCode);
        Assert.Equal(("select_slot", "lot-underground", 0), (answer.Action!.Type, answer.Action.LotCode, answer.Action.FloorNumber));
        Assert.Contains("**G-D10** ở Khu D, Tầng G – Bãi xe ngầm C", answer.Reply);
        Assert.Contains("\n- Sát thang máy nên bạn đi lại nhẹ nhàng", answer.Reply);
        Assert.Contains("\n- Ở tầng gần lối vào nhất còn chỗ nên vào ra nhanh", answer.Reply);
        Assert.EndsWith("chúc bạn đỗ xe thật thuận lợi nhé!", answer.Reply);
    }

    [Fact]
    public void An_electric_car_gets_a_charging_slot_first()
    {
        // Arrange
        IReadOnlyList<LotSlot> slots = [Slot("G-D10", 0, nearElevator: true), Slot("2-E03", 2, LotSlotType.EvCharging)];

        // Act
        var answer = SpotSuggestion.Choose(LotA, [ElectricCar], slots);

        // Assert
        Assert.Equal("2-E03", answer.Action?.SlotCode);
        Assert.Contains("\n- Có trụ sạc để xe điện của bạn vừa gửi vừa sạc đầy pin", answer.Reply);
        // The reply is stored in the conversation and read aloud: no plate number in it
        Assert.DoesNotContain("30A-999.99", answer.Reply);
    }

    [Fact]
    public void Mixed_electric_and_petrol_account_asks_vehicle_type_with_quick_reply_chips()
    {
        // Arrange
        IReadOnlyList<LotSlot> slots = [Slot("G-D10", 0, nearElevator: true), Slot("2-E03", 2, LotSlotType.EvCharging)];

        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar, ElectricCar], slots);

        // Assert
        Assert.Null(answer.Action);
        Assert.NotNull(answer.ExtraActions);
        Assert.Equal(2, answer.ExtraActions!.Count);
        Assert.All(answer.ExtraActions, a => Assert.Equal("quick_reply", a.Type));
        Assert.Contains("Xe điện (có trụ sạc)", answer.ExtraActions[0].Label);
        Assert.Contains("Xe xăng / dầu (ô thường)", answer.ExtraActions[1].Label);
        Assert.Contains("Bãi xe nhiều tầng A", answer.Reply);
        Assert.DoesNotContain("51K-123.45", answer.Reply);
        Assert.DoesNotContain("30A-999.99", answer.Reply);
    }

    [Fact]
    public void Mixed_account_picks_ev_or_standard_slot_when_user_chooses_type()
    {
        // Arrange
        IReadOnlyList<LotSlot> slots = [Slot("G-D10", 0, nearElevator: true), Slot("2-E03", 2, LotSlotType.EvCharging)];

        // Act
        var evAnswer = SpotSuggestion.Choose(LotA, [PetrolCar, ElectricCar], slots, wantsCharging: true);
        var stdAnswer = SpotSuggestion.Choose(LotA, [PetrolCar, ElectricCar], slots, wantsStandard: true);

        // Assert
        Assert.Equal("2-E03", evAnswer.Action?.SlotCode);
        Assert.Equal("G-D10", stdAnswer.Action?.SlotCode);
        Assert.Null(evAnswer.ExtraActions);
        Assert.Null(stdAnswer.ExtraActions);
    }

    [Fact]
    public void Mixed_account_does_not_ask_when_lot_has_no_free_ev_slots()
    {
        // Arrange
        IReadOnlyList<LotSlot> slots = [Slot("G-D10", 0, nearElevator: true), Slot("2-E03", 2, LotSlotType.EvCharging, free: false)];

        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar, ElectricCar], slots);

        // Assert
        Assert.Equal("G-D10", answer.Action?.SlotCode);
        Assert.Null(answer.ExtraActions);
    }

    [Fact]
    public async Task AnswerAsync_handles_chip_detail_and_short_followup_after_vehicle_type_question()
    {
        // Arrange
        var lotD = new ParkingLotInfo(100_003, "lot-diagonal", "Bãi xe ngoài trời D", "44 Nguyễn Cơ Thạch", 10.77, 106.72,
            200, 136, 30000, 50000, "24/7", true, false, true, false) { VehicleTypes = [VehicleCategories.Car] };
        var slots = new[]
        {
            Slot("G-A01", 0),
            new LotSlot("EV01", 0, "Ngoài trời", "Zone EV", 1, LotSlotType.EvCharging, true, false)
        };
        var backend = StubBackend.Over(
            new SmartParking.Assistant.Infrastructure.Backend.Mock.MockParkingBackendClient(
                Microsoft.Extensions.Options.Options.Create(new SmartParking.Assistant.Infrastructure.Configuration.MockDataOptions { Seed = 42 }),
                NullLogger<SmartParking.Assistant.Infrastructure.Backend.Mock.MockParkingBackendClient>.Instance),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([lotD])),
            (nameof(IParkingBackendClient.GetLotSlotsAsync), _ => Task.FromResult<IReadOnlyList<LotSlot>>(slots)),
            (nameof(IParkingBackendClient.GetUserVehiclesAsync), _ => Task.FromResult<IReadOnlyList<VehicleInfo>>([PetrolCar, ElectricCar])));
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", UserId = "u1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };

        // Act 1: user has both EV and petrol vehicles and lot has both free EV and standard slots -> ask via quick_reply chips
        var ask = await SpotSuggestion.AnswerAsync("Gợi ý chỗ đỗ tối ưu cho mình", null, context, backend, NullLogger.Instance, CancellationToken.None);

        // Assert 1
        Assert.NotNull(ask);
        Assert.Null(ask!.Action);
        Assert.Equal(2, ask.ExtraActions?.Count);
        Assert.Contains("Bãi xe ngoài trời D", ask.Reply);

        // Act 2a: user clicks the petrol chip ("Gợi ý chỗ đỗ tối ưu cho xe xăng ở Bãi xe ngoài trời D")
        var chipReply = await SpotSuggestion.AnswerAsync(ask.ExtraActions![1].Detail!, ask.Reply, context, backend, NullLogger.Instance, CancellationToken.None);
        // Act 2b: or user types a short follow-up ("xe xăng")
        var typedReply = await SpotSuggestion.AnswerAsync("xe xăng", ask.Reply, context, backend, NullLogger.Instance, CancellationToken.None);

        // Assert 2
        Assert.Equal("G-A01", chipReply?.Action?.SlotCode);
        Assert.Equal("G-A01", typedReply?.Action?.SlotCode);
    }

    [Fact]
    public void Charging_slots_stay_for_electric_cars_and_vip_accessible_and_monthly_slots_for_their_users()
    {
        // Arrange
        IReadOnlyList<LotSlot> slots =
        [
            Slot("G-A01", 0, LotSlotType.EvCharging, nearElevator: true),
            Slot("G-A02", 0, LotSlotType.Vip, nearElevator: true),
            Slot("G-A03", 0, LotSlotType.Accessible, nearElevator: true),
            Slot("G-A04", 0, LotSlotType.MonthlyPass, nearElevator: true),
            Slot("3-R20", 3)
        ];

        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], slots);

        // Assert
        Assert.Equal("3-R20", answer.Action?.SlotCode);
    }

    [Fact]
    public void A_guest_gets_a_standard_slot_and_is_told_signing_in_picks_by_vehicle()
    {
        // Act
        var guest = SpotSuggestion.Choose(LotA, [], [Slot("G-B05", 0)], signedIn: false);
        var noVehicle = SpotSuggestion.Choose(LotA, [], [Slot("G-B05", 0)], signedIn: true);

        // Assert
        Assert.Equal("G-B05", guest.Action?.SlotCode);
        Assert.Contains("\n- Nằm đầu dãy Khu B nên rất dễ tìm", guest.Reply);   // a fact of the slot, not a made-up perk
        Assert.Contains("Bạn đăng nhập thì mình chọn theo xe", guest.Reply);
        Assert.Contains("Bạn thêm xe ở trang Xe của tôi", noVehicle.Reply);
    }

    [Fact]
    public void A_full_lot_suggests_nothing()
    {
        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], [Slot("G-D10", 0, free: false), Slot("G-A01", 0, LotSlotType.Vip)]);

        // Assert
        Assert.Null(answer.Action);
        Assert.Contains("không còn ô trống phù hợp", answer.Reply);
    }

    [Fact]
    public void A_lot_without_a_slot_layout_says_so()
    {
        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], []);

        // Assert
        Assert.Null(answer.Action);
        Assert.Contains("chưa có sơ đồ ô", answer.Reply);
    }

    [Fact]
    public void A_vehicle_the_lot_does_not_take_gets_no_slot()
    {
        // Act
        var answer = SpotSuggestion.Choose(LotA, [Motorbike], [Slot("G-D10", 0)]);

        // Assert
        Assert.Null(answer.Action);
        Assert.Equal("Bãi xe nhiều tầng A chỉ nhận ô tô 4–7 chỗ, chưa nhận xe máy như xe của bạn.", answer.Reply);
    }

    [Fact]
    public void Asking_for_a_charging_slot_gets_one_without_an_electric_car()
    {
        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], [Slot("G-D10", 0, nearElevator: true), Slot("1-E03", 1, LotSlotType.EvCharging)],
            wantsCharging: true);

        // Assert
        Assert.Equal("1-E03", answer.Action?.SlotCode);
        Assert.StartsWith("Bãi xe nhiều tầng A có 1 ô sạc xe điện, còn 1 ô trống.", answer.Reply);
        Assert.Contains("\n- Có trụ sạc xe điện, bạn vừa gửi xe vừa sạc đầy pin", answer.Reply);
    }

    [Fact]
    public void The_short_tariff_is_listed_one_rule_per_line()
    {
        // Arrange
        var lot = LotA with { PriceNote = "dưới 15 phút miễn phí; 30.000đ cho 90 phút đầu; vé tháng 1.500.000đ" };

        // Act
        var answer = SpotSuggestion.Choose(lot, [PetrolCar], [Slot("G-D10", 0)]);

        // Assert
        Assert.Contains("\n**Giá gửi xe:**\n- Dưới 15 phút miễn phí\n- 30.000đ cho 90 phút đầu\n", answer.Reply);
        Assert.DoesNotContain("vé tháng", answer.Reply);
    }

    [Fact]
    public void Asking_for_a_charging_slot_where_there_is_none_says_so_and_offers_a_standard_slot()
    {
        // Act
        var none = SpotSuggestion.Choose(LotA, [PetrolCar], [Slot("G-D10", 0)], wantsCharging: true);
        var allTaken = SpotSuggestion.Choose(LotA, [PetrolCar], [Slot("G-D10", 0), Slot("1-E03", 1, LotSlotType.EvCharging, free: false)],
            wantsCharging: true);

        // Assert
        Assert.StartsWith("Bãi xe nhiều tầng A không có ô sạc xe điện. Mình gợi ý ô thường thay thế.", none.Reply);
        Assert.StartsWith("Bãi xe nhiều tầng A có 1 ô sạc xe điện nhưng hiện đều đang có xe.", allTaken.Reply);
        Assert.Equal("G-D10", allTaken.Action?.SlotCode);
    }

    [Fact]
    public void Asking_only_whether_there_is_a_charger_answers_without_picking_a_slot()
    {
        // Act
        var yes = SpotSuggestion.Choose(LotA, [], [Slot("G-D10", 0), Slot("1-E03", 1, LotSlotType.EvCharging)], wantsCharging: true, pickSlot: false);
        var none = SpotSuggestion.Choose(LotA, [], [Slot("G-D10", 0)], wantsCharging: true, pickSlot: false);

        // Assert
        Assert.Null(yes.Action);
        Assert.StartsWith("Bãi xe nhiều tầng A có 1 ô sạc xe điện, còn 1 ô trống. Bạn muốn mình chọn giúp", yes.Reply);
        Assert.Null(none.Action);
        Assert.StartsWith("Bãi xe nhiều tầng A không có ô sạc xe điện. Bạn muốn", none.Reply);
    }

    [Theory]
    [InlineData("bãi nào có trụ sạc xe điện?")]   // searches lots, not a slot
    [InlineData("bãi nào gần đây còn chỗ?")]
    [InlineData("gợi ý bãi đỗ gần chợ Bến Thành")]
    [InlineData("tên của tôi là gì?")]
    public async Task Other_questions_are_left_to_the_model(string message)
    {
        // Arrange: a backend that would fail the test if the question were taken
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };

        // Act
        var answer = await SpotSuggestion.AnswerAsync(message, null, context, null!, NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.Null(answer);
    }

    [Theory]
    [InlineData("Gợi ý chỗ đỗ tối ưu cho mình")]
    [InlineData("chọn giúp mình một chỗ đỗ")]
    public async Task A_slot_request_without_a_lot_picks_the_open_lot_with_most_free_spots(string message)
    {
        // Arrange: no GPS; lot C has more free spots than lot A
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };
        var backend = System.Reflection.DispatchProxy.Create<IParkingBackendClient, LotsOnlyBackend>();

        // Act
        var answer = await SpotSuggestion.AnswerAsync(message, null, context, backend, NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.NotNull(answer?.Action);
        Assert.StartsWith("Bạn chưa chọn bãi nên mình chọn **Bãi xe ngầm C**, bãi đang mở còn nhiều chỗ trống nhất (80 chỗ).", answer.Reply);
    }

    [Fact]
    public async Task A_slot_request_without_a_lot_asks_which_lot_when_none_has_a_free_spot()
    {
        // Arrange
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };
        var backend = System.Reflection.DispatchProxy.Create<IParkingBackendClient, FullLotsBackend>();

        // Act
        var answer = await SpotSuggestion.AnswerAsync("Gợi ý chỗ đỗ tối ưu cho mình", null, context, backend, NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.Null(answer?.Action);
        Assert.Equal("Bạn muốn đỗ xe ở bãi nào? Hiện có: **Bãi xe nhiều tầng A**, **Bãi xe ngầm C**. Bạn nhắn tên bãi giúp mình nhé.", answer?.Reply);
    }

    public class FullLotsBackend : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IParkingBackendClient.GetParkingLotsAsync) =>
                Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA with { AvailableSpots = 0 }, LotC with { AvailableSpots = 0 }]),
            _ => throw new InvalidOperationException($"{method?.Name} must not be called")
        };
    }

    [Fact]
    public async Task The_lot_name_answering_the_ask_back_gets_the_slot()
    {
        // Arrange: the previous reply is Navi's "which lot?" question
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };
        var backend = System.Reflection.DispatchProxy.Create<IParkingBackendClient, LotsOnlyBackend>();
        var askBack = SmartParking.Assistant.Application.Tools.ParkingLots.LotNameMatcher.AskWhichLot("đỗ xe", [LotA, LotC]);

        // Act
        var answer = await SpotSuggestion.AnswerAsync("Bãi xe ngầm C", askBack, context, backend, NullLogger.Instance, CancellationToken.None);
        var other = await SpotSuggestion.AnswerAsync("thôi khỏi", askBack, context, backend, NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.Equal("B-A01", answer?.Action?.SlotCode);   // office lot C: the slot nearer the elevator
        Assert.Null(other);
    }

    public class LotsOnlyBackend : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IParkingBackendClient.GetParkingLotsAsync) => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, LotC with { AvailableSpots = 80 }]),
            nameof(IParkingBackendClient.GetLotSlotsAsync) => Task.FromResult<IReadOnlyList<LotSlot>>([At("B-A01", -30, -24), At("B-E07", -10, 14)]),
            _ => throw new InvalidOperationException($"{method?.Name} must not be called")
        };
    }

    private static readonly ParkingLotInfo LotC = LotA with { Id = 100_003, Code = "lot-underground", Name = "Bãi xe ngầm C" };

    private static LotSlot At(string code, float x, float z, int floor = 0) => Slot(code, floor) with { X = x, Z = z };

    private static LotSlot At(string code, float x, float z, float rotationY, int floor = 0, bool nearElevator = false) =>
        At(code, x, z, floor) with { RotationY = rotationY, IsNearElevator = nearElevator };

    private const float AlongZ = MathF.PI / 2;   // a slot box turned to open onto a lane running along z

    [Fact]
    public void A_car_park_picks_the_slot_ahead_on_the_one_way_lane_not_the_one_behind_the_gate()
    {
        // Arrange: lot A's gate is the south-west corner (-32.5, 9.4) and traffic runs east first. G-B08 is 6 m from the gate
        // but opens onto the west lane, reached only after the whole loop (175 m); G-A05 is 20 m ahead on the south lane.
        IReadOnlyList<LotSlot> slots = [At("G-B08", -38.5f, 9.3f, AlongZ), At("G-A05", -19.2f, 16f, MathF.PI)];

        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], slots);

        // Assert
        Assert.Equal("G-A05", answer.Action?.SlotCode);
        Assert.Contains("- Gần cổng vào nhất theo chiều xe chạy trong các ô trống ở tầng này", answer.Reply);
    }

    [Fact]
    public void The_same_free_slots_get_a_different_pick_in_a_car_park_and_an_office_lot()
    {
        // Arrange: Khôi 16/11 – a car park suggests the slot nearest the gate, a building lot the one by the elevator
        IReadOnlyList<LotSlot> slots = [At("G-D08", -16.1f, -17.8f, 0, nearElevator: true), At("G-A05", -19.2f, 16f, MathF.PI)];
        var office = LotProfiles.For(LotA) with { Category = LotCategory.Office };

        // Act
        var carPark = SpotSuggestion.Choose(LotA, [PetrolCar], slots);
        var building = SpotSuggestion.Choose(LotA, [PetrolCar], slots, profile: office);

        // Assert
        Assert.Equal(("G-A05", "G-D08"), (carPark.Action?.SlotCode, building.Action?.SlotCode));
    }

    [Fact]
    public void An_office_lot_without_elevator_slots_free_picks_the_shortest_walk_to_the_elevator()
    {
        // Arrange: lot C's elevator stands at (0, -27.4) by row A; E07 is far from it
        IReadOnlyList<LotSlot> slots =
            [At("B-E07", -13.5f, 5.4f, 0), At("B-A09", -8.1f, -27.4f, 0), At("B-A10", -5.4f, -27.4f, 0, nearElevator: true) with { IsFree = false }];

        // Act
        var answer = SpotSuggestion.Choose(LotC, [PetrolCar], slots);

        // Assert
        Assert.Equal("B-A09", answer.Action?.SlotCode);
        Assert.Contains("- Gần thang máy lên tòa nhà nhất trong các ô trống ở tầng này", answer.Reply);
    }

    [Fact]
    public void A_hospital_lot_puts_the_lowest_floor_before_the_elevator()
    {
        // Arrange: patients avoid ramps, so a ground-floor slot beats an elevator slot upstairs
        var hospital = LotProfiles.For(LotC) with { Category = LotCategory.Hospital };
        IReadOnlyList<LotSlot> slots = [At("1-A10", -5.4f, -27.4f, 0, floor: 1, nearElevator: true), At("B-E07", -13.5f, 5.4f, 0)];

        // Act
        var hospitalPick = SpotSuggestion.Choose(LotC, [PetrolCar], slots, profile: hospital);
        var officePick = SpotSuggestion.Choose(LotC, [PetrolCar], slots);

        // Assert
        Assert.Equal(("B-E07", "1-A10"), (hospitalPick.Action?.SlotCode, officePick.Action?.SlotCode));
    }

    [Theory]
    [InlineData(LotCategory.Parking, false)]
    [InlineData(LotCategory.Residential, false)]
    [InlineData(LotCategory.Office, true)]
    [InlineData(LotCategory.Mall, true)]
    [InlineData(LotCategory.Hotel, true)]
    [InlineData(LotCategory.Transit, true)]
    [InlineData(LotCategory.Hospital, true)]
    public void Building_lots_prefer_the_elevator_and_car_parks_the_gate(LotCategory category, bool prefersElevator) =>
        Assert.Equal(prefersElevator, (LotProfiles.For(LotA) with { Category = category }).PrefersElevator);

    // Expected: Navi's FE route (naviRoute.ts) for the same slots of the live layout (16/11), measured from the gate
    [Theory]
    [InlineData("bai-xe-nguyen-hue", "G-B08", 0, -38.5f, 9.3f, AlongZ, 175.3f)]     // just behind the gate: the whole loop
    [InlineData("bai-xe-nguyen-hue", "G-A01", 0, -30f, 16f, MathF.PI, 9.1f)]         // first slot ahead on the south lane
    [InlineData("bai-xe-nguyen-hue", "1-L20", 1, 27.3f, 2.8f, 0, 175.3f)]            // upper floor gate (28, 9.4)
    [InlineData("bai-xe-nguyen-hue", "G-D08", 0, -16.1f, -17.8f, 0, 140.8f)]         // north lane, elevator row
    [InlineData("lot-underground", "B-O08", 1, -41.4f, -4.05f, AlongZ, 262.85f)]       // B2, the west lane runs north
    [InlineData("lot-underground", "B-E07", 0, -13.5f, 5.4f, 0, 203.9f)]               // east of the B1 gate on the westward lane
    [InlineData("lot-underground", "B-G01", 0, -41.4f, -22.95f, AlongZ, 50.3f)]        // corner slot beyond the lane end
    public void The_drive_follows_the_one_way_lanes_like_the_map_route(string lotCode, string code, int floor, float x, float z, float rotationY,
        float expected)
    {
        // Arrange
        var profile = LotProfiles.For(LotA with { Code = lotCode });

        // Act
        var drive = profile.DriveDistance(At(code, x, z, rotationY, floor));

        // Assert
        Assert.NotNull(drive);
        Assert.InRange(drive!.Value, expected - 0.5f, expected + 0.5f);
    }

    [Fact]
    public void A_slot_turned_across_every_lane_still_gets_a_drive_along_the_lanes()
    {
        // Arrange: a lot drawn with east-west lanes only; a slot turned along z has no lane of its own direction
        var profile = new LotProfile(LotCategory.Parking, [(0f, 0f)], [((0f, 0f), (40f, 0f))], null);

        // Act
        var drive = profile.DriveDistance(At("G-A01", 30f, 4f, AlongZ));

        // Assert: 30 m along the lane, 4 m into the slot – not a distance to the map origin
        Assert.Equal(34f, drive!.Value, 0.01f);
    }

    [Fact]
    public void A_slot_no_lane_reaches_has_no_drive_and_no_gate_claim()
    {
        // Arrange: the gate lane leads away and nothing comes back
        var profile = new LotProfile(LotCategory.Parking, [(0f, 0f)], [((0f, 0f), (40f, 0f)), ((0f, 20f), (40f, 20f))], null);
        IReadOnlyList<LotSlot> slots = [At("G-A01", 10f, 22f, 0)];

        // Act
        var drive = profile.DriveDistance(slots[0]);
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], slots, profile: profile);

        // Assert
        Assert.Null(drive);
        Assert.DoesNotContain("cổng vào", answer.Reply);
    }

    [Fact]
    public void A_lot_without_known_entrance_keeps_the_zone_order()
    {
        // Arrange
        var other = LotC with { Code = "bai-moi", HasElevator = false };
        IReadOnlyList<LotSlot> slots = [At("G-E07", -10, 14), At("G-A01", -30, -24)];

        // Act
        var answer = SpotSuggestion.Choose(other, [PetrolCar], slots);

        // Assert
        Assert.Equal("G-A01", answer.Action?.SlotCode);
        Assert.DoesNotContain("cổng vào", answer.Reply);
    }

    [Fact]
    public async Task Answer_handles_ambiguous_ask_back_near_place_followup_and_propagates_session_and_cancel()
    {
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", UserId = "u1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };
        // Two lots share the same name: the matcher must not pick one
        var lotA2 = LotA with { Id = 100_004, Code = "lot-a2" };
        var evBackend = StubBackend.Over(
            new SmartParking.Assistant.Infrastructure.Backend.Mock.MockParkingBackendClient(
                Microsoft.Extensions.Options.Options.Create(new SmartParking.Assistant.Infrastructure.Configuration.MockDataOptions { Seed = 42 }),
                NullLogger<SmartParking.Assistant.Infrastructure.Backend.Mock.MockParkingBackendClient>.Instance),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, lotA2, LotC])),
            (nameof(IParkingBackendClient.GetLotSlotsAsync), _ => Task.FromResult<IReadOnlyList<LotSlot>>(
                [Slot("G-D10", 0), Slot("1-E01", 1, LotSlotType.EvCharging)])),
            (nameof(IParkingBackendClient.GetUserVehiclesAsync), _ => Task.FromResult<IReadOnlyList<VehicleInfo>>([PetrolCar])));

        // Ambiguous ask-back lists only the matching lots
        var askBack = SmartParking.Assistant.Application.Tools.ParkingLots.LotNameMatcher.AskWhichLot("đỗ xe", [LotA, lotA2, LotC]);
        var ambiguous = await SpotSuggestion.AnswerAsync("Bãi xe nhiều tầng A", askBack, context, evBackend, NullLogger.Instance, CancellationToken.None);
        Assert.Null(ambiguous!.Action);
        Assert.Contains("Bãi xe nhiều tầng A", ambiguous.Reply);
        Assert.DoesNotContain("Bãi xe ngầm C", ambiguous.Reply);

        // NearPlace returns null even when slot is asked without a single lot
        Assert.Null(await SpotSuggestion.AnswerAsync("gợi ý chỗ đỗ tối ưu gần chợ Bến Thành", null, context, evBackend, NullLogger.Instance, CancellationToken.None));

        // Follow-up asking for charging after a PickedPrefix reply picks an EV slot
        var followup = await SpotSuggestion.AnswerAsync("có trụ sạc ev không?",
            "Mình đã chọn cho bạn ô **G-D10** ở Khu D, Tầng G – Bãi xe ngầm C.", context, evBackend, NullLogger.Instance, CancellationToken.None);
        Assert.Equal("1-E01", followup!.Action?.SlotCode);

        // BackendSessionExpiredException and caller cancellation propagate
        var expiredBackend = StubBackend.Over(evBackend,
            (nameof(IParkingBackendClient.GetUserVehiclesAsync), _ => Task.FromException<IReadOnlyList<VehicleInfo>>(new BackendSessionExpiredException())));
        await Assert.ThrowsAsync<BackendSessionExpiredException>(() =>
            SpotSuggestion.AnswerAsync("chỗ đỗ tối ưu ở Bãi xe ngầm C", null, context, expiredBackend, NullLogger.Instance, CancellationToken.None));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SpotSuggestion.AnswerAsync("chỗ đỗ tối ưu ở Bãi xe ngầm C", null, context,
                StubBackend.Over(evBackend, (nameof(IParkingBackendClient.GetLotSlotsAsync), _ => throw new OperationCanceledException(cts.Token))),
                NullLogger.Instance, cts.Token));
    }

    [Fact]
    public void Choose_covers_occupied_chargers_mixed_vehicles_no_price_and_non_one_way_gate()
    {
        var occupiedCharger = SpotSuggestion.Choose(LotA, [], [Slot("1-E01", 1, LotSlotType.EvCharging, free: false)],
            wantsCharging: true, pickSlot: false);
        Assert.Null(occupiedCharger.Action);
        Assert.Contains("hiện đều đang có xe", occupiedCharger.Reply);

        var fullForCharging = SpotSuggestion.Choose(LotA, [], [Slot("1-E01", 1, LotSlotType.EvCharging, free: false)],
            wantsCharging: true, pickSlot: true);
        Assert.Null(fullForCharging.Action);
        Assert.Contains("hiện đều đang có xe", fullForCharging.Reply);
        Assert.Contains("không còn ô trống phù hợp", fullForCharging.Reply);

        // Mixed vehicles: motorbike unaccepted, EV accepted → EV slot picked
        var mixed = SpotSuggestion.Choose(LotA, [Motorbike, ElectricCar], [Slot("G-A01", 0), Slot("1-E01", 1, LotSlotType.EvCharging)]);
        Assert.Equal("1-E01", mixed.Action?.SlotCode);

        // Guests asking for charging don't get the sign-in vehicle hint; PriceNote "chưa có bảng giá" omits price block; no one-way lanes uses Manhattan gate wording
        var noPriceLot = LotA with { PriceNote = "chưa có bảng giá" };
        var simpleGate = new LotProfile(LotCategory.Parking, [(0f, 0f)], [], null);
        var pick = SpotSuggestion.Choose(noPriceLot, [], [At("G-A02", 10, 0), At("G-A01", 10, 0)],
            signedIn: false, wantsCharging: true, profile: simpleGate);
        Assert.Equal("G-A01", pick.Action?.SlotCode);
        Assert.DoesNotContain("**Giá gửi xe:**", pick.Reply);
        Assert.DoesNotContain("Bạn đăng nhập", pick.Reply);
        Assert.Contains("Gần cổng vào nhất trong các ô trống ở tầng này", pick.Reply);
    }

    [Fact]
    public async Task Topic_change_after_ask_back_returns_null_and_pick_lot_uses_absolute_free_spots_skipping_unknown()
    {
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };
        var askBack = SmartParking.Assistant.Application.Tools.ParkingLots.LotNameMatcher.AskWhichLot("đỗ xe", [LotA, LotC]);
        var lots = new[]
        {
            LotA with { AvailableSpots = 380, TotalCapacity = 401 },
            LotC with { AvailableSpots = 256, TotalCapacity = 258 },
            LotA with { Id = 100_005, Code = "lot-unknown", Name = "Bãi xe D", AvailableSpots = 500, SpotsUnknown = true }
        };
        var backend = StubBackend.Over(
            new SmartParking.Assistant.Infrastructure.Backend.Mock.MockParkingBackendClient(
                Microsoft.Extensions.Options.Options.Create(new SmartParking.Assistant.Infrastructure.Configuration.MockDataOptions { Seed = 42 }),
                NullLogger<SmartParking.Assistant.Infrastructure.Backend.Mock.MockParkingBackendClient>.Instance),
            (nameof(IParkingBackendClient.GetParkingLotsAsync), _ => Task.FromResult<IReadOnlyList<ParkingLotInfo>>(lots)),
            (nameof(IParkingBackendClient.GetLotSlotsAsync), _ => Task.FromResult<IReadOnlyList<LotSlot>>([Slot("G-A01", 0)])));

        Assert.Null(await SpotSuggestion.AnswerAsync("thôi lại về bãi xe nhiều tầng A", askBack, context, backend, NullLogger.Instance, CancellationToken.None));

        var picked = await SpotSuggestion.AnswerAsync("Gợi ý chỗ đỗ tối ưu cho mình", null, context, backend, NullLogger.Instance, CancellationToken.None);
        Assert.NotNull(picked?.Action);
        Assert.StartsWith("Bạn chưa chọn bãi nên mình chọn **Bãi xe nhiều tầng A**, bãi đang mở còn nhiều chỗ trống nhất (380 chỗ).", picked!.Reply);
    }
}

public class FloorQuestionTests
{
    private static readonly ParkingLotInfo ThaoDien = new(100_001, "bai-xe-thao-dien", "Bãi xe Thảo Điền", "12 Quốc Hương", 10.80, 106.73,
        32, 32, 20000, 0, "06:00–22:00", true, false, false, false)
    {
        Floors = [new FloorAvailability("Tầng trệt", 12, 12), new FloorAvailability("Tầng 1", 20, 20)]
    };

    private static readonly ParkingLotInfo NoFloors = ThaoDien with { Id = 100_002, Code = "bai-b", Name = "Bãi xe ngoài trời B", Floors = [] };

    [Theory]
    [InlineData("Bãi Thảo Điền tầng nào còn nhiều chỗ nhất?")]
    [InlineData("bãi xe thảo điền tầng mấy còn chỗ")]
    public void The_floor_with_the_most_free_spots_is_named_with_every_floor(string message)
    {
        // Act
        var answer = FloorQuestion.Answer(message, [ThaoDien, NoFloors]);

        // Assert
        Assert.Equal("Ở Bãi xe Thảo Điền, **Tầng 1** còn nhiều chỗ trống nhất: 20/20 chỗ. Các tầng: Tầng trệt 12/12, Tầng 1 20/20.", answer);
    }

    [Fact]
    public void A_full_lot_says_every_floor_is_full()
    {
        // Arrange
        var full = ThaoDien with { Floors = [new FloorAvailability("Tầng trệt", 0, 12), new FloorAvailability("Tầng 1", 0, 20)] };

        // Act
        var answer = FloorQuestion.Answer("bãi Thảo Điền tầng nào còn chỗ", [full]);

        // Assert
        Assert.Equal("Bãi xe Thảo Điền hiện đã hết chỗ ở tất cả các tầng (Tầng trệt 0/12, Tầng 1 0/20).", answer);
    }

    [Theory]
    [InlineData("bãi nào còn nhiều chỗ nhất?")]                    // no floor question
    [InlineData("xe tôi đỗ ở tầng nào?")]                          // no lot named, not about free spots
    [InlineData("bãi xe ngoài trời B tầng nào còn chỗ?")]          // lot without per-floor counts
    public void Other_questions_are_left_to_the_model(string message) =>
        Assert.Null(FloorQuestion.Answer(message, [ThaoDien, NoFloors]));

    [Fact]
    public void A_free_spots_question_without_a_lot_asks_which_lot() =>
        Assert.Equal("Bạn muốn xem tầng còn chỗ ở bãi nào? Hiện có: **Bãi xe Thảo Điền**, **Bãi xe ngoài trời B**. Bạn nhắn tên bãi giúp mình nhé.",
            FloorQuestion.Answer("tầng nào còn nhiều chỗ nhất?", [ThaoDien, NoFloors]));

    [Theory]
    [InlineData("tầng nào còn nhiều chỗ nhất?", "Bãi xe Thảo Điền mở cửa 24/7.")]                    // the lot of the conversation
    [InlineData("Bãi xe Thảo Điền", "Bạn muốn xem tầng còn chỗ ở bãi nào? Hiện có: ...")]         // answers our ask-back
    public void The_lot_comes_from_the_previous_reply(string message, string previousReply)
    {
        // Act
        var asked = FloorQuestion.IsAsked(message, previousReply);
        var answer = FloorQuestion.Answer(message, [ThaoDien, NoFloors], previousReply);

        // Assert
        Assert.True(asked);
        Assert.StartsWith("Ở Bãi xe Thảo Điền, **Tầng 1**", answer);
    }

    private static readonly ParkingLotInfo MultiStoreyA = new(100_003, "bai-a", "Bãi xe nhiều tầng A", "332 Tô Hiến Thành", 10.77, 106.66,
        401, 380, 10000, 0, "24/7", true, false, true, true)
    {
        Floors =
        [
            new FloorAvailability("Tầng G", 80, 80),
            new FloorAvailability("Tầng 1", 100, 100),
            new FloorAvailability("Tầng 2", 100, 100),
            new FloorAvailability("Tầng 3", 100, 100)
        ]
    };

    private static readonly ParkingLotInfo UndergroundC = new(100_004, "bai-c", "Bãi xe ngầm C", "15 Lê Lợi", 10.77, 106.70,
        258, 256, 20000, 0, "24/7", true, true, true, true)
    {
        Floors = [new FloorAvailability("Hầm B1", 128, 129), new FloorAvailability("Hầm B2", 128, 129)]
    };

    [Theory]
    [InlineData("bãi nhiều tầng A cho xe cao tối đa bao nhiêu mét", null)]
    [InlineData("bãi nhiều tầng nào còn chỗ?", null)]
    [InlineData("còn bãi ngầm C thì sao?", "Bảng giá Bãi xe nhiều tầng A: 20.000đ/giờ.")]
    [InlineData("thôi lại về bãi xe nhiều tầng A", null)]
    [InlineData("thôi lại về bãi xe nhiều tầng A", "Bạn muốn xem tầng còn chỗ ở bãi nào? Hiện có: **Bãi xe nhiều tầng A**, **Bãi xe ngầm C**.")]
    public void Lot_name_containing_tang_and_other_topics_are_not_intercepted(string message, string? previousReply)
    {
        Assert.False(FloorQuestion.IsAsked(message, previousReply));
        Assert.Null(FloorQuestion.Answer(message, [MultiStoreyA, UndergroundC], previousReply));
    }

    [Fact]
    public void Explicit_floor_question_on_multi_storey_lot_still_answers()
    {
        const string message = "bãi nhiều tầng A tầng nào còn nhiều chỗ nhất?";

        Assert.True(FloorQuestion.IsAsked(message));
        var answer = FloorQuestion.Answer(message, [MultiStoreyA, UndergroundC]);
        Assert.NotNull(answer);
        Assert.StartsWith("Ở Bãi xe nhiều tầng A, **Tầng 1** còn nhiều chỗ trống nhất: 100/100 chỗ.", answer);
    }

    [Fact]
    public void Spot_count_question_includes_total_and_per_floor_breakdown()
    {
        const string message = "bãi nhiều tầng A còn bao nhiêu chỗ trống";

        Assert.True(FloorQuestion.IsAsked(message));
        var answer = FloorQuestion.Answer(message, [MultiStoreyA, UndergroundC, NoFloors]);
        Assert.NotNull(answer);
        Assert.Contains("còn 380 chỗ trống", answer);
        Assert.Contains("380/380 chỗ", answer);
        Assert.Contains("Tầng G 80/80", answer);
        Assert.Contains("Tầng 3 100/100", answer);

        var noFloorsAnswer = FloorQuestion.Answer("bãi xe ngoài trời B còn bao nhiêu chỗ trống", [MultiStoreyA, NoFloors]);
        Assert.Equal("Bãi xe ngoài trời B hiện còn 32 chỗ trống (32/32 chỗ).", noFloorsAnswer);

        var unknown = NoFloors with { SpotsUnknown = true };
        Assert.Contains("chưa rõ số chỗ trống", FloorQuestion.Answer("bãi xe ngoài trời B còn bao nhiêu chỗ trống", [unknown])!);
    }

    [Theory]
    [InlineData("Bãi xe Thảo Điền còn chỗ không")]
    [InlineData("bãi nhiều tầng A còn bao nhiêu chỗ trống, nếu còn thì đặt luôn")]
    public void Yes_no_and_booking_spot_questions_are_left_to_the_model(string message)
    {
        Assert.False(FloorQuestion.IsAsked(message));
        Assert.Null(FloorQuestion.Answer(message, [MultiStoreyA, ThaoDien]));
    }
}
