using System.Text.Json.Nodes;
using SmartParking.Assistant.Application.Assistant;

namespace SmartParking.Assistant.UnitTests;

public class NumericGroundingTests
{
    [Fact]
    public void Invented_overnight_fee_is_flagged_as_ungrounded()
    {
        // Arrange
        const string reply = "Phí qua đêm là 50.000đ mỗi đêm.";
        string[] sources = ["Mức phí và khung giờ qua đêm do từng bãi quy định. Hãy hỏi Navi tra bảng giá của bãi đó."];

        // Act
        var ungrounded = NumericGrounding.Ungrounded(reply, sources);

        // Assert
        Assert.Equal(["50.000đ"], ungrounded);
    }

    [Fact]
    public void Real_lot_prices_from_tool_json_are_kept()
    {
        // Arrange
        const string reply = "Bãi A giá 20k/giờ, qua đêm 50.000đ.";
        string[] sources = ["""{"name":"Bãi A","hourly_rate":"20.000đ/giờ","overnight_rate":"50.000đ (22:00–06:00, khách vãng lai)"}"""];

        // Act
        var ungrounded = NumericGrounding.Ungrounded(reply, sources);

        // Assert
        Assert.Empty(ungrounded);
    }

    [Fact]
    public void User_given_time_is_kept()
    {
        // Arrange
        const string reply = "Bạn gửi 3 tiếng từ 9h nhé.";
        string[] sources =
        [
            "mình gửi 3 tiếng từ 9 giờ",
            "Mức phí và khung giờ qua đêm do từng bãi quy định."
        ];

        // Act
        var ungrounded = NumericGrounding.Ungrounded(reply, sources);

        // Assert
        Assert.Empty(ungrounded);
    }

    [Fact]
    public void Policy_percentage_from_document_is_kept()
    {
        // Arrange
        const string reply = "Giá cao điểm không vượt quá 150% giá gốc.";
        string[] sources = ["Bãi có thể áp hệ số tăng giá trong khung giờ cao điểm hoặc khi bãi gần đầy. Giá sau khi tăng không vượt quá 150% giá gốc."];

        // Act
        var ungrounded = NumericGrounding.Ungrounded(reply, sources);

        // Assert
        Assert.Empty(ungrounded);
    }

    [Theory]
    [InlineData("50k", "50.000đ")]
    [InlineData("50.000 đồng", "50000")]
    [InlineData("hệ số 1,2", "multiplier 1.2")]
    [InlineData("x1.5", "1,5")]
    [InlineData("22:00", "22h00")]
    [InlineData("2 giờ", "120 phút")]
    [InlineData("1,5 triệu", "1.500.000đ")]
    public void Equivalent_formats_are_grounded(string replyFigure, string sourceText)
    {
        // Act
        var ungrounded = NumericGrounding.Ungrounded(replyFigure, [sourceText]);

        // Assert
        Assert.Empty(ungrounded);
    }

    [Theory]
    [InlineData("15 phút", "miễn phí theo bảng giá")]
    [InlineData("10%", "hoàn 100%")]
    [InlineData("30.000đ", "20.000đ")]
    public void Unmatched_figures_are_returned(string replyFigure, string sourceText)
    {
        // Act
        var ungrounded = NumericGrounding.Ungrounded(replyFigure, [sourceText]);

        // Assert
        Assert.Equal([replyFigure], ungrounded);
    }

    [Fact]
    public void Numbers_without_recognised_units_are_ignored()
    {
        // Act + Assert
        Assert.Empty(NumericGrounding.Ungrounded("Bãi số 3 ở tầng 2.", []));
        Assert.Empty(NumericGrounding.Ungrounded("5 km", []));
        Assert.Empty(NumericGrounding.Ungrounded("2 tháng", []));
    }

    [Fact]
    public void SafeReply_uses_policy_snippet_and_lot_prices_from_tool_results()
    {
        // Arrange
        var policyPayload = JsonNode.Parse("""
            {"success":true,"data":{"policies":[{"topic":"overnight","title":"Phí qua đêm – Mức phí","content":"Mức phí và khung giờ qua đêm do từng bãi quy định. Hãy hỏi Navi tra bảng giá của bãi đó."}]}}
            """);
        var lotPayload = JsonNode.Parse("""
            {"data":{"lots":[{"name":"Bãi A","hourly_rate":"20.000đ/giờ","overnight_rate":"50.000đ"}]}}
            """);

        // Act
        var policyOnly = NumericGrounding.SafeReply([policyPayload]);
        var withLots = NumericGrounding.SafeReply([policyPayload, lotPayload]);

        // Assert
        Assert.Contains("do từng bãi quy định", policyOnly);
        Assert.Contains("Mức cụ thể tuỳ từng bãi", policyOnly);
        Assert.DoesNotContain("50.000", policyOnly);
        Assert.Contains("Bãi A: 20.000đ/giờ, qua đêm 50.000đ", withLots);
    }
}
