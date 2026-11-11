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
    public void A_free_standard_slot_near_the_elevator_on_the_lowest_floor_is_picked()
    {
        // Arrange
        IReadOnlyList<LotSlot> slots =
        [
            Slot("1-A01", 1, nearElevator: true),
            Slot("G-B05", 0),
            Slot("G-D10", 0, nearElevator: true),
            Slot("G-D02", 0, free: false, nearElevator: true),
            Slot("G-A01", 0, LotSlotType.Vip, nearElevator: true)
        ];

        // Act
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar], slots);

        // Assert
        Assert.Equal("G-D10", answer.Action?.SlotCode);
        Assert.Equal(("select_slot", "bai-xe-nguyen-hue", 0), (answer.Action!.Type, answer.Action.LotCode, answer.Action.FloorNumber));
        Assert.Contains("**G-D10** ở Khu D, Tầng G – Bãi xe nhiều tầng A", answer.Reply);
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
        var answer = SpotSuggestion.Choose(LotA, [PetrolCar, ElectricCar], slots);

        // Assert
        Assert.Equal("2-E03", answer.Action?.SlotCode);
        Assert.Contains("\n- Có trụ sạc để xe điện của bạn vừa gửi vừa sạc đầy pin", answer.Reply);
        // The reply is stored in the conversation and read aloud: no plate number in it
        Assert.DoesNotContain("30A-999.99", answer.Reply);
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
    public async Task A_slot_request_without_a_lot_asks_which_lot(string message)
    {
        // Arrange
        var context = new SmartParking.Assistant.Application.Tools.ToolContext
        {
            ConversationId = "c1", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
        };
        var backend = System.Reflection.DispatchProxy.Create<IParkingBackendClient, LotsOnlyBackend>();

        // Act
        var answer = await SpotSuggestion.AnswerAsync(message, null, context, backend, NullLogger.Instance, CancellationToken.None);

        // Assert
        Assert.NotNull(answer);
        Assert.Null(answer.Action);
        Assert.Equal("Bạn muốn đỗ xe ở bãi nào? Hiện có: **Bãi xe nhiều tầng A**, **Bãi xe ngầm C**. Bạn nhắn tên bãi giúp mình nhé.", answer.Reply);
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
        Assert.Equal("B-E07", answer?.Action?.SlotCode);
        Assert.Null(other);
    }

    public class LotsOnlyBackend : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IParkingBackendClient.GetParkingLotsAsync) => Task.FromResult<IReadOnlyList<ParkingLotInfo>>([LotA, LotC]),
            nameof(IParkingBackendClient.GetLotSlotsAsync) => Task.FromResult<IReadOnlyList<LotSlot>>([At("B-A01", -30, -24), At("B-E07", -10, 14)]),
            _ => throw new InvalidOperationException($"{method?.Name} must not be called")
        };
    }

    private static readonly ParkingLotInfo LotC = LotA with { Id = 100_003, Code = "lot-underground", Name = "Bãi xe ngầm C" };

    private static LotSlot At(string code, float x, float z, int floor = 0) => Slot(code, floor) with { X = x, Z = z };

    [Fact]
    public void Without_an_elevator_the_free_slot_nearest_the_entrance_is_picked()
    {
        // Arrange: lot C B1 enters at the south-west corner (-24, 11); A01 is on the north lane
        IReadOnlyList<LotSlot> slots = [At("B-A01", -30, -24), At("B-E07", -10, 14), At("B-E02", -22, 14, floor: 1)];

        // Act
        var answer = SpotSuggestion.Choose(LotC, [PetrolCar], slots);

        // Assert
        Assert.Equal("B-E07", answer.Action?.SlotCode);
        Assert.Contains("- Gần cổng vào nhất trong các ô trống ở tầng này", answer.Reply);
    }

    [Fact]
    public void A_lot_without_known_entrance_keeps_the_zone_order()
    {
        // Arrange
        var other = LotC with { Code = "bai-moi" };
        IReadOnlyList<LotSlot> slots = [At("G-E07", -10, 14), At("G-A01", -30, -24)];

        // Act
        var answer = SpotSuggestion.Choose(other, [PetrolCar], slots);

        // Assert
        Assert.Equal("G-A01", answer.Action?.SlotCode);
        Assert.DoesNotContain("cổng vào", answer.Reply);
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
}
