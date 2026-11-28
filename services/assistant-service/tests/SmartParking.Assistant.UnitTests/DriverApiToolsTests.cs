using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Infrastructure.Backend.Http;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Plan 27/11 GĐ 8: the driver's own data at fixed paths, with the user's token, trimmed to what the model needs.</summary>
public class DriverApiToolsTests
{
    private sealed class Token(string? value) : IUserAccessToken { public string? Current { get; set; } = value; }

    private sealed class Http(string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://gateway.test/") };
    }

    public static TheoryData<string, string, string, string> Cases => new()
    {
        { "history", """{"success":true,"data":{"items":[{"sessionCode":"S-1","entryLicensePlate":"51K-123.45","slotCode":"A01","checkInDate":"20/11/2026","checkInTime":"08:00","checkOutDate":"20/11/2026","checkOutTime":"10:00","totalDuration":"2 giờ","totalFee":40000,"status":"Completed","checkInStaffName":"Nhân viên A"}]}}""",
            "/api/v1/sessions/history", "40.000đ" },
        { "passes", """{"success":true,"data":[{"subscriptionCode":"SUB-1","parkingLotName":"Bãi A","planType":"Fixed","slotCode":"M01","plateNumber":"51K-123.45","startDate":"2026-11-01T00:00:00Z","endDate":"2026-12-01T00:00:00Z","monthlyFee":1500000,"status":"Active"}]}""",
            "/api/v1/subscriptions/me", "chỗ cố định" },
        { "loyalty", """{"success":true,"data":{"availablePoints":1200,"lifetimePoints":3000,"tier":"Gold","nextTier":"Platinum","nextTierTargetPoints":5000,"minimumRedeemPoints":100}}""",
            "/api/v1/wallet/loyalty", "Platinum" },
        { "vouchers", """{"success":true,"data":[{"code":"SALE10","title":"Giảm 10k","discountAmount":10000,"minOrderAmount":30000,"status":"Active","expiresAt":"2026-12-31T00:00:00Z"}]}""",
            "/api/v1/wallet/loyalty/vouchers", "10.000đ" },
        { "notifications", """{"success":true,"data":{"items":[{"title":"Đặt chỗ thành công","body":"RES-1","isRead":false,"createdAt":"2026-11-27T01:00:00Z"}]}}""",
            "/api/v1/notifications", "Đặt chỗ thành công" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Reads_the_drivers_own_data_with_their_token(string tool, string body, string path, string expected)
    {
        var http = new Http(body);
        var backend = new HybridParkingBackendClient(new Factory(http), new Token("jwt-1"), NullLogger<HybridParkingBackendClient>.Instance);
        AssistantTool t = tool switch
        {
            "history" => new GetMyParkingHistoryTool(backend),
            "passes" => new GetMyMonthlyPassesTool(backend),
            "loyalty" => new GetMyLoyaltyTool(backend),
            "vouchers" => new GetMyVouchersTool(backend),
            _ => new GetMyNotificationsTool(backend)
        };

        var result = await t.InvokeAsync(new ToolArguments(new JsonObject()), Context(), CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(path, http.Last!.RequestUri!.AbsolutePath);
        Assert.Equal("Bearer jwt-1", http.Last.Headers.Authorization?.ToString());
        var json = JsonSerializer.Serialize(result.Data, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains(expected, json);
        Assert.DoesNotContain("Nhân viên A", json);   // staff names are not the driver's business
    }

    [Fact]
    public void No_tool_moves_money_or_touches_credentials()
    {
        string[] forbidden = ["withdraw", "transfer", "topup", "pin", "password", "vneid", "pay-booking", "redeem"];
        var paths = new MyDataTool[]
        {
            new GetMyParkingHistoryTool(null!), new GetMyMonthlyPassesTool(null!), new GetMyLoyaltyTool(null!),
            new GetMyVouchersTool(null!), new GetMyNotificationsTool(null!)
        }.Select(t => (string)t.GetType().GetProperty("Path", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(t)!);

        Assert.All(paths, p => Assert.DoesNotContain(forbidden, f => p.Contains(f)));
    }

    private const string Passes = """{"success":true,"data":[{"id":"11111111-2222-3333-4444-555555555555","subscriptionCode":"SUB-1","parkingLotName":"Bãi A","monthlyFee":1500000,"endDate":"2026-12-01T00:00:00Z","cancellationRefundPercent":50,"status":"Active"}]}""";

    [Fact]
    public async Task Renewing_a_pass_is_a_draft_for_the_users_own_pass()
    {
        var backend = new HybridParkingBackendClient(new Factory(new Http(Passes)), new Token("jwt-1"), NullLogger<HybridParkingBackendClient>.Instance);

        var result = await new PrepareRenewMonthlyPassTool(backend).InvokeAsync(
            new ToolArguments(new JsonObject { ["months"] = 3 }), Context(), CancellationToken.None);

        var pending = Assert.IsType<PendingAction>(result.PendingAction);
        Assert.Equal((PendingActionKind.RenewMonthlyPass, "11111111-2222-3333-4444-555555555555", 3), (pending.Kind, pending.TargetId, pending.Months));
        Assert.Contains("3 × 1.500.000đ = 4.500.000đ", pending.Summary);
    }

    [Fact]
    public async Task Cancelling_an_unknown_pass_code_asks_which_one()
    {
        var backend = new HybridParkingBackendClient(new Factory(new Http(Passes)), new Token("jwt-1"), NullLogger<HybridParkingBackendClient>.Instance);

        var result = await new PrepareCancelMonthlyPassTool(backend).InvokeAsync(
            new ToolArguments(new JsonObject { ["pass_code"] = "SUB-999" }), Context(), CancellationToken.None);

        Assert.Equal("PASS_CHOICE_NEEDED", result.ErrorCode);
        Assert.Contains("SUB-1", result.ErrorMessage);
    }

    [Fact]
    public void Codes_in_a_notification_never_reach_the_model() =>   // review 28/11
        Assert.Equal("Mã OTP của bạn là ••••", GetMyNotificationsTool.Body("Mã OTP của bạn là 482913"));

    [Fact]
    public async Task A_paged_pass_list_is_read_and_a_cancelled_pass_is_not_offered()   // review 28/11
    {
        const string paged = """{"success":true,"data":{"items":[{"id":"11111111-2222-3333-4444-555555555555","subscriptionCode":"SUB-1","status":"Cancelled"},{"id":"22222222-2222-3333-4444-555555555555","subscriptionCode":"SUB-2","parkingLotName":"Bãi B","monthlyFee":1000000,"status":"Active"}]}}""";
        var backend = new HybridParkingBackendClient(new Factory(new Http(paged)), new Token("jwt-1"), NullLogger<HybridParkingBackendClient>.Instance);

        var result = await new PrepareRenewMonthlyPassTool(backend).InvokeAsync(new ToolArguments(new JsonObject { ["months"] = 1 }), Context(), CancellationToken.None);

        Assert.Equal("22222222-2222-3333-4444-555555555555", Assert.IsType<PendingAction>(result.PendingAction).TargetId);
    }

    private static ToolContext Context() => new()
    {
        ConversationId = "c1", UserId = "user001", UserMessage = "x", Now = DateTimeOffset.Now, PendingActionTtl = TimeSpan.FromMinutes(5)
    };
}
