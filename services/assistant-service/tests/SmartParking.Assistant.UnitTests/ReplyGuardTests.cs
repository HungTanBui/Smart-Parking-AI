using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Tools;

namespace SmartParking.Assistant.UnitTests;

public class ReplyGuardTests
{
    private const string Note = " (Hệ thống tạm chưa lấy được số chỗ, bạn hỏi lại sau ít phút nhé.)";

    [Theory]
    [InlineData("**Bãi xe Nguyễn Huệ** hiện còn chỗ.", "**Bãi xe Nguyễn Huệ** hiện chưa rõ số chỗ trống.")]
    [InlineData("Bãi xe Nguyễn Huệ – cách 0,6 km, còn **401/401** chỗ, mở cửa 24/7", "Bãi xe Nguyễn Huệ – cách 0,6 km, chưa rõ số chỗ trống, mở cửa 24/7")]
    [InlineData("Bãi xe Nguyễn Huệ đã hết chỗ trống.", "Bãi xe Nguyễn Huệ chưa rõ số chỗ trống.")]
    [InlineData("Bãi xe Nguyễn Huệ còn 12 chỗ trống, giá 30.000đ.", "Bãi xe Nguyễn Huệ chưa rõ số chỗ trống, giá 30.000đ.")]
    public void A_spot_claim_without_a_count_is_replaced(string reply, string expected)
    {
        // Act
        var result = ReplyGuard.WithoutSpotClaims(reply);

        // Assert
        Assert.Equal(expected + Note, result);
    }

    [Fact]
    public void A_reply_without_a_spot_claim_is_kept()
    {
        // Arrange
        const string reply = "Gửi 3 tiếng tại Bãi xe Nguyễn Huệ ước tính 50.000đ. Vé tháng còn 5 suất.";

        // Act + Assert
        Assert.Same(reply, ReplyGuard.WithoutSpotClaims(reply));
    }

    // ── Several lots in one reply: each claim is checked against the lot it follows ──
    private static readonly ReplyGuard.LotSpots NguyenHue = new("Bãi xe Nguyễn Huệ", 74, 401) { Counts = new HashSet<int> { 74, 401, 12, 101 } };
    private static readonly ReplyGuard.LotSpots ThaoDien = new("Bãi xe Thảo Điền", 0, 50) { Counts = new HashSet<int> { 0, 50 } };
    private static readonly ReplyGuard.LotSpots Landmark = new("Bãi đỗ Landmark 81", 230, 500) { Counts = new HashSet<int> { 230, 500 } };
    private static readonly ReplyGuard.LotSpots NoCount = new("Bãi xe Lê Lợi", null, null);

    [Fact]
    public void A_reply_listing_lots_with_their_true_counts_is_kept()
    {
        // Arrange
        const string reply = "1. **Bãi xe Nguyễn Huệ** – còn **74/401** chỗ\n2. **Bãi xe Thảo Điền** – đã hết chỗ\n3. **Bãi đỗ Landmark 81** – còn 230 chỗ trống";

        // Act + Assert
        Assert.Same(reply, ReplyGuard.WithGroundedSpots(reply, [NguyenHue, ThaoDien, Landmark]));
    }

    [Fact]
    public void A_wrong_count_for_one_lot_is_corrected_without_touching_the_others()
    {
        // Arrange: the old shortcut assumed one lot and rewrote every claim
        const string reply = "Bãi xe Nguyễn Huệ còn 74 chỗ, Bãi đỗ Landmark 81 còn 74 chỗ trống, Bãi xe Thảo Điền còn 5 chỗ.";

        // Act
        var result = ReplyGuard.WithGroundedSpots(reply, [NguyenHue, ThaoDien, Landmark]);

        // Assert
        Assert.Equal("Bãi xe Nguyễn Huệ còn 74 chỗ, Bãi đỗ Landmark 81 còn 230 chỗ trống, Bãi xe Thảo Điền hết chỗ.", result);
    }

    [Fact]
    public void Only_the_lot_without_a_count_loses_its_claim()
    {
        // Act
        var result = ReplyGuard.WithGroundedSpots("Bãi xe Lê Lợi còn 20 chỗ; Bãi xe Nguyễn Huệ còn **74/401** chỗ.", [NguyenHue, NoCount]);

        // Assert
        Assert.Equal("Bãi xe Lê Lợi chưa rõ số chỗ trống; Bãi xe Nguyễn Huệ còn **74/401** chỗ." + Note, result);
    }

    [Fact]
    public void A_floor_count_of_the_lot_is_not_taken_for_a_wrong_lot_count() =>
        Assert.Equal("Bãi xe Nguyễn Huệ còn 74 chỗ, Tầng G còn 12 chỗ.",
            ReplyGuard.WithGroundedSpots("Bãi xe Nguyễn Huệ còn 90 chỗ, Tầng G còn 12 chỗ.", [NguyenHue]));

    [Fact]
    public void With_one_lot_a_claim_before_its_name_is_checked_too() =>
        Assert.Equal("Còn 74 chỗ ở Bãi xe Nguyễn Huệ.", ReplyGuard.WithGroundedSpots("Còn 9 chỗ ở Bãi xe Nguyễn Huệ.", [NguyenHue]));

    [Theory]
    [InlineData("Bãi xe Nguyễn Huệ đã hết chỗ.", "Bãi xe Nguyễn Huệ còn 74 chỗ.")]   // no floor of it is full
    [InlineData("Bãi xe Nguyễn Huệ còn 30000 chỗ.", "Bãi xe Nguyễn Huệ còn 74 chỗ.")]   // the price is not a spot count
    public void A_claim_matching_no_spot_count_of_the_lot_is_corrected(string reply, string expected)
    {
        // Arrange: counts as read from a tool result that also has prices and ids
        var spots = ReplyGuard.SpotsIn([System.Text.Json.Nodes.JsonNode.Parse("""
            {"lot_id":100000,"name":"Bãi xe Nguyễn Huệ","available_spots":74,"total_capacity":401,"hourly_rate":"30000","first_block_price":30000,
             "floors":[{"floor":"Tầng G","available_spots":12,"total_spots":101}],"monthly_plans":[{"remaining":0}]}
            """)]);

        // Act + Assert
        Assert.Equal(expected, ReplyGuard.WithGroundedSpots(reply, spots));
    }

    [Fact]
    public void A_count_that_is_not_a_whole_number_is_read_as_unknown_instead_of_failing() =>
        Assert.Null(Assert.Single(ReplyGuard.SpotsIn([System.Text.Json.Nodes.JsonNode.Parse("""{"name":"Bãi A","available_spots":"nhiều"}""")])).Available);

    [Fact]
    public void Lots_and_counts_are_read_from_the_tool_results()
    {
        // Arrange
        var result = System.Text.Json.Nodes.JsonNode.Parse("""
            {"status":"ok","data":{"lots":[
              {"lot_id":100000,"name":"Bãi xe Nguyễn Huệ","available_spots":74,"total_capacity":401,
               "floors":[{"floor":"Tầng G","available_spots":12,"total_spots":101}]},
              {"lot_id":100001,"name":"Bãi xe Lê Lợi","spots_note":"Chưa lấy được số chỗ trống"}]}}
            """);

        // Act
        var spots = ReplyGuard.SpotsIn([result, null]);

        // Assert
        Assert.Equal([("Bãi xe Nguyễn Huệ", (int?)74, (int?)401), ("Bãi xe Lê Lợi", null, null)], spots.Select(s => (s.Name, s.Available, s.Total)));
        Assert.Contains(12, spots[0].Counts);
    }

    [Fact]
    public void A_round_of_only_not_ready_features_is_answered_word_for_word()
    {
        // Arrange
        var account = ToolResult.Error(ToolRegistry.NotAvailable, "Xin lỗi bạn nhé, phần tài khoản mình chưa hỗ trợ được.");
        var reservations = ToolResult.Error(ToolRegistry.NotAvailable, "Xin lỗi bạn nhé, phần xem chỗ đã đặt mình chưa hỗ trợ được.");

        // Act
        var single = ReplyGuard.NotAvailableReply([account]);
        var two = ReplyGuard.NotAvailableReply([account, reservations, account]);

        // Assert
        Assert.Equal(account.ErrorMessage, single);
        Assert.Equal($"{account.ErrorMessage} {reservations.ErrorMessage}", two);
    }

    [Fact]
    public void A_round_with_real_data_or_another_error_is_left_to_the_model()
    {
        // Arrange
        var notReady = ToolResult.Error(ToolRegistry.NotAvailable, "Xin lỗi bạn nhé, phần tài khoản mình chưa hỗ trợ được.");

        // Act + Assert
        Assert.Null(ReplyGuard.NotAvailableReply([notReady, ToolResult.Ok(new { lots = 1 })]));
        Assert.Null(ReplyGuard.NotAvailableReply([notReady, ToolResult.Error("BACKEND_ERROR", "Hệ thống đang gặp sự cố…")]));
        Assert.Null(ReplyGuard.NotAvailableReply([]));
    }

    [Theory]
    [InlineData("two_wheeler", "Đi ô tô tới Bãi xe Thảo Điền mất khoảng 14 phút.", "Đi xe máy tới Bãi xe Thảo Điền mất khoảng 14 phút.")]
    [InlineData("walking", "Nếu đi ô tô thì mất 2 phút.", "Nếu đi bộ thì mất 2 phút.")]
    [InlineData("transit", "Đi ô tô tới bãi mất 20 phút.", "Đi xe buýt tới bãi mất 20 phút.")]
    [InlineData("driving", "Đi ô tô tới bãi mất 2 phút.", "Đi ô tô tới bãi mất 2 phút.")]
    [InlineData("two_wheeler", "Bãi này chỉ nhận ô tô, đi xe máy mất 5 phút.", "Bãi này chỉ nhận ô tô, đi xe máy mất 5 phút.")]
    public void A_route_reply_names_the_travel_mode_that_was_looked_up(string mode, string reply, string expected) =>
        Assert.Equal(expected, ReplyGuard.WithTravelMode(reply, mode));

    [Theory]
    [InlineData("MISSING_FIELDS", "mình đã ghi nhận Bãi A, xe 51G-123.45. Bạn muốn gửi đến mấy giờ?", "Mình đã ghi nhận Bãi A, xe 51G-123.45. Bạn muốn gửi đến mấy giờ?")]
    [InlineData(ToolCallRepair.BookingIdUnknown, "mình chưa thấy mã đặt chỗ này trong các đặt chỗ của bạn. Bạn muốn huỷ đặt chỗ nào?", "Mình chưa thấy mã đặt chỗ này trong các đặt chỗ của bạn. Bạn muốn huỷ đặt chỗ nào?")]
    [InlineData("VEHICLE_NOT_OWNED", "biển số này không thuộc tài khoản của bạn nên mình không tra được. Mình chỉ xem được xe bạn đã đăng ký.", "Biển số này không thuộc tài khoản của bạn nên mình không tra được. Mình chỉ xem được xe bạn đã đăng ký.")]
    public void Question_reply_returns_server_text_for_missing_fields_unknown_booking_and_unowned_vehicle(string code, string message, string expected)
    {
        var error = ToolResult.Error(code, message);

        Assert.Equal(expected, ReplyGuard.QuestionReply([error]));
        Assert.Null(ReplyGuard.QuestionReply([ToolResult.Ok(new { lots = 1 }), error]));
    }

    // N-12: lot names already start with "Bãi"; other "bãi" words stay
    [Theory]
    [InlineData("Chưa đặt được chỗ: bãi Bãi xe nhiều tầng A yêu cầu bạn đồng ý.", "Chưa đặt được chỗ: Bãi xe nhiều tầng A yêu cầu bạn đồng ý.")]
    [InlineData("Gợi ý ở bãi **Bãi xe ngoài trời B**.", "Gợi ý ở **Bãi xe ngoài trời B**.")]
    [InlineData("Bãi Bãi xe ngầm C còn 5 chỗ.", "Bãi xe ngầm C còn 5 chỗ.")]
    [InlineData("Bãi QA Lot A còn chỗ, bãi bên cạnh đã đầy.", "Bãi QA Lot A còn chỗ, bãi bên cạnh đã đầy.")]
    [InlineData("Phí ra bãi Bãixe là sai chính tả.", "Phí ra bãi Bãixe là sai chính tả.")]
    public void A_lot_word_before_a_name_starting_with_it_is_said_once(string reply, string expected) =>
        Assert.Equal(expected, ReplyGuard.WithoutDoubledLotWord(reply));
}
