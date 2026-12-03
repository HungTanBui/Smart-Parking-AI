using System.Reflection;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Api.Auth;
using SmartParking.Assistant.Api.Configuration;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Abstractions.Directions;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Common;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Application.Tools.Directions;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

/// <summary>A Backend that forwards to the mock except for the methods a test overrides (to simulate failures).</summary>
public class StubBackend : DispatchProxy
{
    public IParkingBackendClient Target { get; set; } = null!;
    public Dictionary<string, Func<object?[]?, object?>> Overrides { get; } = [];

    public static IParkingBackendClient Over(IParkingBackendClient target, params (string Method, Func<object?[]?, object?> Body)[] overrides)
    {
        var proxy = Create<IParkingBackendClient, StubBackend>();
        var stub = (StubBackend)(object)proxy;
        stub.Target = target;
        foreach (var (method, body) in overrides) stub.Overrides[method] = body;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (Overrides.TryGetValue(targetMethod!.Name, out var body)) return body(args);
        try { return targetMethod.Invoke(Target, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }
}

public class ToolEdgeCaseTests
{
    private static readonly MockParkingBackendClient Backend =
        new(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);

    private static ToolArguments Args(string json) => new((JsonObject)JsonNode.Parse(json)!);

    private static ToolContext Context(string? userId = "user001", GeoPoint? location = null, string? message = null) => new()
    {
        ConversationId = "c1",
        UserId = userId,
        Location = location,
        UserMessage = message,
        Now = VietnamTime.Now,
        PendingActionTtl = TimeSpan.FromMinutes(15)
    };

    private sealed class FakeDirections(Func<DirectionsResult> answer) : IDirectionsService
    {
        public bool IsConfigured => true;
        public Task<DirectionsResult> GetDirectionsAsync(GeoPoint origin, GeoPoint destination, TravelMode mode, CancellationToken ct) =>
            Task.FromResult(answer());
    }

    private static GetDirectionsTool Directions(Func<DirectionsResult> answer, string embedKey = "") =>
        new(Backend, new FakeDirections(answer), Options.Create(new GoogleMapsOptions { EmbedApiKey = embedKey }), NullLogger<GetDirectionsTool>.Instance);

    private static readonly DirectionsResult TwoRoutes = new(
    [
        new RouteInfo("Xa lộ Hà Nội", 900, 6000, "12–18 phút", ["Có trạm thu phí"], [new RouteStep("Đi thẳng", "200 m", "1 phút")]),
        new RouteInfo("Lê Văn Việt", 1100, 6500, null, [], [])
    ], [new ModeDuration("Walking", 4000)], FromCache: false);

    // ───────────────────────── directions / navigation ─────────────────────────

    [Fact]
    public async Task Directions_list_alternatives_and_other_modes_with_the_embed_api_map()
    {
        var result = await Directions(() => TwoRoutes, embedKey: "maps-key")
            .InvokeAsync(Args("""{"lot_id":7}"""), Context(location: new GeoPoint(10.84, 106.81), message: "đi xe buýt tới đó"), CancellationToken.None);

        var data = result.ToModelPayload()["data"]!;
        Assert.Equal("transit", data["travel_mode"]!.GetValue<string>());
        Assert.Equal("Lê Văn Việt", data["alternative_routes"]![0]!["via"]!.GetValue<string>());
        Assert.Equal("Walking", data["other_modes"]![0]!["travel_mode"]!.GetValue<string>());
        Assert.Contains(result.Actions, a => a.Url?.Contains("embed/v1/directions?key=maps-key") == true && a.Url.Contains("mode=transit"));
    }

    [Fact]
    public async Task Directions_without_gps_or_service_still_offer_the_map_buttons()
    {
        var noGps = await Directions(() => TwoRoutes, embedKey: "maps-key")
            .InvokeAsync(Args("""{"lot_id":7}"""), Context(message: "đi bộ tới đó"), CancellationToken.None);
        Assert.Equal("LOCATION_UNAVAILABLE", noGps.ErrorCode);
        Assert.Contains(noGps.Actions, a => a.Url?.Contains("embed/v1/place?key=maps-key") == true);

        var down = await Directions(() => throw new DirectionsUnavailableException("hết quota"))
            .InvokeAsync(Args("""{"lot_id":7}"""), Context(location: new GeoPoint(10.84, 106.81), message: "đi bộ"), CancellationToken.None);
        Assert.Equal("DIRECTIONS_UNAVAILABLE", down.ErrorCode);
        Assert.Contains(down.Actions, a => a.Url?.Contains("dirflg=w") == true);

        var keyless = await Directions(() => TwoRoutes).InvokeAsync(Args("""{"lot_id":7}"""), Context(), CancellationToken.None);
        Assert.Contains(keyless.Actions, a => a.Url?.Contains("output=embed") == true && a.Url.Contains("?q=") );
    }

    [Theory]
    [InlineData("{}", "MISSING_LOT")]
    [InlineData("""{"lot_id":987654}""", "LOT_NOT_FOUND")]
    public async Task Directions_and_navigation_need_a_real_lot(string json, string code)
    {
        Assert.Equal(code, (await Directions(() => TwoRoutes).InvokeAsync(Args(json), Context(), CancellationToken.None)).ErrorCode);
        var navigation = new StartNavigationTool(Backend, Options.Create(new GoogleMapsOptions()));
        Assert.Equal(code, (await navigation.InvokeAsync(Args(json), Context(), CancellationToken.None)).ErrorCode);
    }

    // ───────────────────────── tool registry error handling ─────────────────────────

    private sealed class ThrowingTool(string name, Func<ToolResult> body) : AssistantTool
    {
        public override string Name => name;
        public override string Description => "test";
        public override JsonObject? Parameters => null;
        public override Task<ToolResult> InvokeAsync(ToolArguments args, ToolContext context, CancellationToken ct) => Task.FromResult(body());
    }

    private static ToolRegistry Registry(params AssistantTool[] tools) => new(tools, NullLogger<ToolRegistry>.Instance);

    private static LlmToolCall Call(string name) => new("c", name, new JsonObject());

    [Fact]
    public async Task Registry_turns_failures_into_user_readable_errors_and_adds_recovery_hints()
    {
        var registry = Registry(
            new ThrowingTool("missing_feature", () => throw new BackendFeatureUnavailableException("sơ đồ ô")),
            new ThrowingTool("crash", () => throw new InvalidOperationException("boom")),
            new ThrowingTool("lot_guess", () => ToolResult.Error("LOT_NOT_FOUND", "Không có bãi #99.")),
            new ThrowingTool("past", () => ToolResult.Error("START_IN_PAST", "Thời gian bắt đầu đã qua.")),
            new ThrowingTool("expired", () => throw new BackendSessionExpiredException()),
            new ThrowingTool("cancelled", () => throw new OperationCanceledException()));

        Assert.Equal(ToolRegistry.NotAvailable, (await registry.InvokeAsync(Call("missing_feature"), Context(), CancellationToken.None)).ErrorCode);
        Assert.Equal("BACKEND_ERROR", (await registry.InvokeAsync(Call("crash"), Context(), CancellationToken.None)).ErrorCode);
        // Recovery hints go to the model (next_step); the message stays a sentence for the user (26/11: a hint leaked, reply went generic)
        var lotGuess = await registry.InvokeAsync(Call("lot_guess"), Context(), CancellationToken.None);
        Assert.Contains("get_parking_lots", lotGuess.NextStep);
        Assert.False(ReplyGuard.LeaksInternals(lotGuess.ErrorMessage!));
        var past = await registry.InvokeAsync(Call("past"), Context(), CancellationToken.None);
        Assert.Contains("\"mai\" là ngày", past.NextStep);
        Assert.Contains("Bây giờ là", past.ErrorMessage);
        Assert.False(ReplyGuard.LeaksInternals(past.ErrorMessage!));
        await Assert.ThrowsAsync<BackendSessionExpiredException>(() => registry.InvokeAsync(Call("expired"), Context(), CancellationToken.None));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => registry.InvokeAsync(Call("cancelled"), Context(), cts.Token));
    }

    // ───────────────────────── account / spot suggestion ─────────────────────────

    [Fact]
    public async Task Find_my_car_refuses_a_plate_from_another_account_and_finds_an_owned_one()
    {
        var tool = new FindMyCarTool(Backend);
        Assert.Equal("VEHICLE_NOT_OWNED",
            (await tool.InvokeAsync(Args("""{"plate_number":"30G-888.88"}"""), Context(), CancellationToken.None)).ErrorCode);
        Assert.True((await tool.InvokeAsync(Args("""{"plate_number":"51K12345"}"""), Context(), CancellationToken.None)).Success);
    }

    [Fact]
    public async Task Spot_suggestion_explains_backend_gaps_and_survives_a_vehicle_service_failure()
    {
        const string ask = "Gợi ý chỗ đỗ tối ưu cho mình ở Bãi đỗ Landmark 81";

        var unavailable = await SpotSuggestion.AnswerAsync(ask, null, Context(), Backend, NullLogger.Instance, CancellationToken.None);
        Assert.Contains("chưa hỗ trợ", unavailable!.Reply);

        var broken = StubBackend.Over(Backend, ("GetLotSlotsAsync", _ => throw new TimeoutException()));
        var failed = await SpotSuggestion.AnswerAsync(ask, null, Context(), broken, NullLogger.Instance, CancellationToken.None);
        Assert.Contains("chưa lấy được tình trạng các ô", failed!.Reply);

        IReadOnlyList<LotSlot> slots = [new("G-A01", 0, "Tầng G", "Khu A", 1, LotSlotType.Standard, true, false)];
        var noVehicles = StubBackend.Over(Backend,
            ("GetLotSlotsAsync", _ => Task.FromResult(slots)),
            ("GetUserVehiclesAsync", _ => throw new HttpRequestException("vehicle service down")));
        var answer = await SpotSuggestion.AnswerAsync(ask, null, Context(), noVehicles, NullLogger.Instance, CancellationToken.None);
        Assert.Equal("G-A01", answer!.Action?.SlotCode);
    }

    // ───────────────────────── time parsing ─────────────────────────

    [Theory]
    [InlineData("2026-10-01T09:00+07:00", true, "09:00 01/10/2026")]
    [InlineData("2026-10-01T02:00Z", true, "09:00 01/10/2026")]
    [InlineData("2026-10-01T09:00", true, "09:00 01/10/2026")]
    [InlineData("ngày mai+07:00", false, null)]
    [InlineData("không phải giờ", false, null)]
    [InlineData("  ", false, null)]
    public void Model_times_are_read_as_vietnam_time(string input, bool ok, string? formatted)
    {
        Assert.Equal(ok, VietnamTime.TryParse(input, out var value));
        if (ok) Assert.Equal(formatted, VietnamTime.Format(value));
    }

    [Fact]
    public void Every_weekday_has_a_vietnamese_name()
    {
        var monday = new DateTimeOffset(2026, 10, 26, 9, 0, 0, TimeSpan.FromHours(7));
        var names = Enumerable.Range(0, 7).Select(d => VietnamTime.DayOfWeekName(monday.AddDays(d))).ToList();
        Assert.Equal(["thứ Hai", "thứ Ba", "thứ Tư", "thứ Năm", "thứ Sáu", "thứ Bảy", "Chủ nhật"], names);
    }

    // ───────────────────────── API auth helpers ─────────────────────────

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static DefaultHttpContext Http(string? authorization = null, params Claim[] claims)
    {
        var http = new DefaultHttpContext();
        if (claims.Length > 0) http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        if (authorization is not null) http.Request.Headers.Authorization = authorization;
        return http;
    }

    [Fact]
    public void Current_user_comes_from_the_token_claims_or_the_dev_header_only_in_test_environments()
    {
        var auth = new AuthOptions { AllowDevUserHeader = true };
        Assert.Equal("u-42", HttpCurrentUser.Resolve(Http(null, new Claim("uid", "u-42")), new Env("Production"), auth));
        Assert.Null(HttpCurrentUser.Resolve(Http(null, new Claim("role", "user")), new Env("Production"), auth));
        Assert.Null(HttpCurrentUser.Resolve(null, new Env("Production"), auth));

        var dev = Http();
        dev.Request.Headers["X-Dev-User-Id"] = "user001";
        Assert.Equal("user001", HttpCurrentUser.Resolve(dev, new Env("Development"), auth));
        Assert.Null(HttpCurrentUser.Resolve(dev, new Env("Production"), auth));
        dev.Request.Headers["X-Dev-User-Id"] = new string('x', 65);
        Assert.Null(HttpCurrentUser.Resolve(dev, new Env("Demo"), auth));
    }

    [Fact]
    public void Access_token_is_forwarded_only_for_an_authenticated_bearer_request()
    {
        string? Token(HttpContext? http) => new HttpUserAccessToken(new HttpContextAccessor { HttpContext = http }).Current;

        Assert.Equal("abc.def", Token(Http("Bearer abc.def ", new Claim("sub", "u1"))));
        Assert.Null(Token(Http("Basic xyz", new Claim("sub", "u1"))));
        Assert.Null(Token(Http("Bearer abc.def")));   // header present but the token did not validate
        Assert.Null(Token(null));
    }
}
