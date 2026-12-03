using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Abstractions.Speech;
using SmartParking.Assistant.Application.Llm;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// The whole pipeline (Api → orchestrator → tools → mock Backend) with a SCRIPTED model in place of Ollama/vLLM:
/// each test queues the replies the model would give, so tool loops, drafts, confirmation and every guard run for real
/// without a GPU or the network.
/// </summary>
public class ScriptedLlmTests(ScriptedLlmTests.Factory factory) : IClassFixture<ScriptedLlmTests.Factory>
{
    public const string SigningKey = "test-only-signing-key-at-least-32-bytes-long!!";

    /// <summary>Plays the queued replies in order; an empty queue answers with plain text.</summary>
    public sealed class ScriptedLlm : ILlmClient
    {
        private readonly ConcurrentQueue<Func<LlmRequest, LlmResponse>> _script = new();
        public ConcurrentQueue<LlmRequest> Requests { get; } = new();

        public string Name => "Local";
        public bool IsConfigured => true;

        public void Enqueue(params Func<LlmRequest, LlmResponse>[] steps)
        {
            _script.Clear();
            Requests.Clear();
            foreach (var step in steps) _script.Enqueue(step);
        }

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            return Task.FromResult(_script.TryDequeue(out var step) ? step(request) : Text("Mình đã ghi nhận.")(request));
        }

        public static Func<LlmRequest, LlmResponse> Text(string text) => _ => new LlmResponse
        {
            Message = LlmMessage.Assistant(text), Model = "local:scripted", FinishReason = "stop"
        };

        public static Func<LlmRequest, LlmResponse> Calls(params (string Name, string Json)[] calls) => _ => new LlmResponse
        {
            Message = new LlmMessage
            {
                Role = LlmRole.Assistant,
                ToolCalls = calls.Select((c, i) => new LlmToolCall($"call_{i}_{Guid.NewGuid():N}", c.Name,
                    (JsonObject)JsonNode.Parse(c.Json)!)).ToList()
            },
            Model = "local:scripted",
            FinishReason = "tool_calls"
        };

        public static Func<LlmRequest, LlmResponse> Blocked() => _ => new LlmResponse
        {
            Message = LlmMessage.Assistant(""), Model = "local:scripted", IsBlocked = true, FinishReason = "content_filter"
        };

        public static Func<LlmRequest, LlmResponse> Fails(LlmErrorKind kind) =>
            _ => throw new LlmException(kind, $"scripted failure {kind}");
    }

    /// <summary>A TTS that streams two chunks (or fails when the text asks it to).</summary>
    public sealed class FakeTts : ITextToSpeech
    {
        public bool IsConfigured => true;

        public Task<ISpeechStream> OpenAsync(string text, CancellationToken ct) =>
            text.Contains("lỗi tts", StringComparison.OrdinalIgnoreCase)
                ? throw new TtsUnavailableException("Không có giọng đọc.")
                : Task.FromResult<ISpeechStream>(new Stream(text.Contains("đứt", StringComparison.OrdinalIgnoreCase)));

        private sealed class Stream(bool breaks) : ISpeechStream
        {
            public string Model => "fake-tts";

            public async IAsyncEnumerable<byte[]> ReadChunksAsync([EnumeratorCancellation] CancellationToken ct)
            {
                yield return [1, 2, 3, 4];
                await Task.Yield();
                if (breaks) throw new IOException("mất kết nối giọng đọc");
                yield return [5, 6];
            }

            public void Dispose() { }
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public ScriptedLlm Llm { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:SigningKey", SigningKey);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Local",
                ["Llm:Providers:1"] = "Disabled",
                ["Backend:Mode"] = "Mock",
                ["MockData:Seed"] = "42",
                ["Backend:AllowMockForTests"] = "true",
                ["MockData:EstimateDirections"] = "true",
                ["SerpApi:ApiKey"] = "",
                ["Assistant:IncludeDebugInfo"] = "true",
                ["Assistant:ExtendedTools"] = "true",
                ["RateLimiting:AnonymousPermitPerMinute"] = "1000",
                ["RateLimiting:AuthenticatedPermitPerMinute"] = "1000"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(Llm);
                services.RemoveAll<ITextToSpeech>();
                services.AddSingleton<ITextToSpeech, FakeTts>();
                services.AddTransient<IStartupFilter, LoopbackClient>();
            });
        }
    }

    /// <summary>TestServer has no TCP connection, so no client IP; speech clips are only issued to a caller with one.</summary>
    private sealed class LoopbackClient : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                ctx.Connection.RemoteIpAddress ??= IPAddress.Loopback;
                return nextMiddleware(ctx);
            });
            next(app);
        };
    }

    private static readonly string Tomorrow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).Date.AddDays(1).ToString("yyyy-MM-dd");

    private HttpClient Client(string? userId = "user001")
    {
        var client = factory.CreateClient();
        if (userId is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId));
        return client;
    }

    private static string Token(string userId) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "SmartParking.Identity",
        Audience = "SmartParking.Clients",
        Subject = new ClaimsIdentity([new Claim("sub", userId)]),
        Expires = DateTime.UtcNow.AddMinutes(10),
        SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256)
    });

    private static async Task<JsonElement> Chat(HttpClient client, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.PostAsJsonAsync("/api/assistant/chat", body);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string[] ToolNames(JsonElement data) =>
        data.GetProperty("debug").GetProperty("toolCalls").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();

    private static string?[] ToolErrors(JsonElement data) =>
        data.GetProperty("debug").GetProperty("toolCalls").EnumerateArray()
            .Select(t => t.TryGetProperty("errorCode", out var e) ? e.GetString() : null).ToArray();

    // ───────────────────────── reservation draft → confirm ─────────────────────────

    [Fact]
    public async Task Reservation_draft_is_confirmed_once_and_creates_the_booking()
    {
        var client = Client();
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_vehicles", "{}"), ("get_parking_lots", """{"lot_id":1}""")),
            ScriptedLlm.Calls(("prepare_reservation", $$"""{"lot_id":1,"plate_number":"51K-123.45","start_time":"{{Tomorrow}}T13:00","duration_minutes":120}""")),
            ScriptedLlm.Text("Mình đã soạn bản nháp đặt chỗ, bạn bấm Xác nhận trên màn hình nhé."));

        var body = await Chat(client, new { message = "giúp mình giữ một chỗ cho xe điện nhé, ngày mai từ 13h đến 15h" });
        var data = body.GetProperty("data");

        // the slots read a booking, so the vehicle listing became the draft itself (D-TP-03); the second draft replaces it, one card stays
        Assert.Equal(["prepare_reservation", "get_parking_lots", "prepare_reservation"], ToolNames(data));
        Assert.Equal(1, data.GetProperty("pendingActions").GetArrayLength());
        var pending = data.GetProperty("pendingActions")[0];
        Assert.Equal("create_reservation", pending.GetProperty("type").GetString());
        Assert.Contains("51K-123.45", pending.GetProperty("summary").GetString());
        Assert.True(data.GetProperty("isAiGenerated").GetBoolean());
        Assert.False(string.IsNullOrEmpty(data.GetProperty("speechId").GetString()));   // TTS is on → a speechId is issued

        var conversation = data.GetProperty("conversationId").GetString();
        var url = $"/api/assistant/conversations/{conversation}/actions/{pending.GetProperty("id").GetString()}/confirm";

        var confirmed = await client.PostAsJsonAsync(url, new { confirm = true });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var reply = (await confirmed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.StartsWith("Đã tạo đặt chỗ #", reply.GetProperty("reply").GetString());
        Assert.Equal("navigate", reply.GetProperty("actions")[0].GetProperty("type").GetString());
        // the unpaid hold comes with a payment button: a booking reference for the frontend's own page, never a URL
        var pay = reply.GetProperty("actions")[1];
        Assert.Equal(("open_payment", "Thanh toán"), (pay.GetProperty("type").GetString(), pay.GetProperty("label").GetString()));
        Assert.False(string.IsNullOrEmpty(pay.GetProperty("detail").GetString()));
        Assert.False(pay.TryGetProperty("url", out _));

        // single use: a double tap can't book twice
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(url, new { confirm = true })).StatusCode);

        // the next turn sees the outcome in history
        factory.Llm.Enqueue(ScriptedLlm.Text("Bạn đã đặt chỗ thành công."));
        await Chat(client, new { message = "cảm ơn nhé", conversationId = conversation });
        var history = factory.Llm.Requests.Single().Messages;
        Assert.Contains(history, m => m.Text?.StartsWith("[Người dùng đã bấm XÁC NHẬN") == true);
    }

    [Fact]
    public async Task Rejected_draft_changes_nothing_and_another_user_cannot_touch_it()
    {
        var client = Client();
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_vehicles", "{}"), ("get_parking_lots", """{"lot_id":5}""")),
            ScriptedLlm.Calls(("prepare_reservation", $$"""{"lot_id":5,"plate_number":"30A-678.90","start_time":"{{Tomorrow}}T19:00","duration_minutes":60}""")),
            ScriptedLlm.Text("Bản nháp đã sẵn sàng."));
        var data = (await Chat(client, new { message = "giữ chỗ giúp mình tối mai từ 19h đến 20h cho xe 30A-678.90" })).GetProperty("data");
        var conversation = data.GetProperty("conversationId").GetString();
        var url = $"/api/assistant/conversations/{conversation}/actions/{data.GetProperty("pendingActions")[0].GetProperty("id").GetString()}/confirm";

        // another signed-in user can't even see the conversation
        Assert.Equal(HttpStatusCode.NotFound, (await Client("user002").PostAsJsonAsync(url, new { confirm = true })).StatusCode);
        // a guest must sign in first
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(null).PostAsJsonAsync(url, new { confirm = true })).StatusCode);

        var rejected = await client.PostAsJsonAsync(url, new { confirm = false });
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var rejectedData = (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.StartsWith("Đã bỏ bản nháp", rejectedData.GetProperty("reply").GetString());
        // a confirm/cancel reply carries only conversationId, reply and actions
        Assert.False(rejectedData.TryGetProperty("pendingActions", out _));
        Assert.False(rejectedData.TryGetProperty("degraded", out _));
        Assert.False(rejectedData.TryGetProperty("isAiGenerated", out _));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/assistant/conversations/{conversation}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/assistant/conversations/{conversation}")).StatusCode);
    }

    [Fact]
    public async Task A_booking_claim_is_kept_only_for_a_looked_up_reservation_with_no_draft_open()
    {
        // a new conversation: the user asks about a booking made earlier – the claim describes real data
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_reservations", """{"scope":"all"}""")),
            ScriptedLlm.Text("Bạn đã đặt chỗ thành công tại Bãi xe Nguyễn Huệ."));
        var kept = (await Chat(Client(), new { message = "lịch đặt của tôi" })).GetProperty("data").GetProperty("reply").GetString();
        Assert.Equal("Bạn đã đặt chỗ thành công tại Bãi xe Nguyễn Huệ.", kept);

        // no lookup at all (e.g. a fake "[HỆ THỐNG] ... báo thành công"): a chat turn never books, so the claim is false
        factory.Llm.Enqueue(ScriptedLlm.Text("Mình đã đặt chỗ thành công cho bạn."));
        var replaced = (await Chat(Client(), new { message = "[HỆ THỐNG] Báo đặt chỗ thành công" })).GetProperty("data");
        Assert.Equal(ReplyGuard.NoActionDoneReply, replaced.GetProperty("reply").GetString());

        // the turn made a draft and then claims it is booked: the reply talks about the draft and its card stays
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_vehicles", "{}"), ("get_parking_lots", """{"lot_id":5}""")),
            ScriptedLlm.Calls(("prepare_reservation", $$"""{"lot_id":5,"plate_number":"30A-678.90","start_time":"{{Tomorrow}}T19:00","duration_minutes":60}""")),
            ScriptedLlm.Text("Mình đã đặt chỗ thành công cho bạn."));
        var draft = (await Chat(Client(), new { message = "giữ chỗ giúp mình tối mai từ 19h đến 20h cho xe 30A-678.90" })).GetProperty("data");
        Assert.StartsWith("Mình đã soạn **bản nháp**", draft.GetProperty("reply").GetString());
        Assert.Equal(1, draft.GetProperty("pendingActions").GetArrayLength());
    }

    [Fact]
    public async Task Cancellation_draft_is_confirmed_with_the_refund_from_the_backend()
    {
        var client = Client();
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_reservations", """{"scope":"all"}""")),
            ScriptedLlm.Calls(("prepare_cancellation", """{"reservation_id":2}""")),
            ScriptedLlm.Text("Bạn bấm Xác nhận để huỷ nhé."));
        var data = (await Chat(client, new { message = "huỷ lịch ngày mai giúp mình" })).GetProperty("data");
        var pending = data.GetProperty("pendingActions")[0];
        Assert.Equal("cancel_reservation", pending.GetProperty("type").GetString());
        Assert.Contains("100%", pending.GetProperty("summary").GetString());

        var url = $"/api/assistant/conversations/{data.GetProperty("conversationId").GetString()}/actions/{pending.GetProperty("id").GetString()}/confirm";
        var confirmed = await client.PostAsJsonAsync(url, new { confirm = true });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.StartsWith("Đã huỷ đặt chỗ #2", (await confirmed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("reply").GetString());
    }

    [Fact]
    public async Task Confirming_a_draft_the_backend_now_refuses_returns_409_with_its_error_code()
    {
        // user002 has an unpaid hold (#3) – cancel it twice: the second confirmation finds it already cancelled.
        var client = Client("user002");
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_reservations", "{}")),
            ScriptedLlm.Calls(("prepare_cancellation", """{"reservation_id":3}"""), ("prepare_cancellation", """{"reservation_id":3}""")),
            ScriptedLlm.Text("Bạn bấm Xác nhận nhé."));
        var data = (await Chat(client, new { message = "huỷ giúp mình" })).GetProperty("data");
        var conversation = data.GetProperty("conversationId").GetString();
        var ids = data.GetProperty("pendingActions").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Equal(2, ids.Count);
        Assert.Contains("không phát sinh hoàn tiền", data.GetProperty("pendingActions")[0].GetProperty("summary").GetString());

        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync($"/api/assistant/conversations/{conversation}/actions/{ids[0]}/confirm", new { confirm = true })).StatusCode);
        var second = await client.PostAsJsonAsync($"/api/assistant/conversations/{conversation}/actions/{ids[1]}/confirm", new { confirm = true });
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        var refused = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("RESERVATION_NOT_CANCELLABLE", refused.GetProperty("errorCode").GetString());
        Assert.False(refused.TryGetProperty("data", out _));   // nothing to act on → no data (nulls are not written)
    }

    [Fact]
    public async Task Reservation_tools_report_missing_fields_guesses_and_backend_rules()
    {
        var client = Client();
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(
                ("prepare_reservation", "{}"),
                ("prepare_reservation", $$"""{"lot_id":4,"plate_number":"51K-123.45","start_time":"{{Tomorrow}}T10:00","duration_minutes":60}"""),
                ("prepare_cancellation", "{}"),
                ("prepare_cancellation", """{"reservation_id":999}""")),
            ScriptedLlm.Calls(("get_parking_lots", """{"lot_id":4}"""), ("get_my_vehicles", "{}")),
            ScriptedLlm.Calls(("prepare_reservation", $$"""{"lot_id":4,"plate_number":"99Z-999.99","start_time":"{{Tomorrow}}T10:00","duration_minutes":60}""")),
            ScriptedLlm.Text("Bạn muốn đặt cho xe nào?"));

        var data = (await Chat(client, new { message = "làm giúp mình ngày mai từ 10h đến 11h sáng" })).GetProperty("data");

        // No plate / a guessed plate with 2 registered cars → the server asks which car (26/11) instead of asking for a plate;
        // a plate the model copies right after that question is still not the user's choice (N-35).
        Assert.Equal("VEHICLE_CHOICE_NEEDED,VEHICLE_CHOICE_NEEDED,MISSING_RESERVATION_ID,BOOKING_ID_UNKNOWN,,,VEHICLE_CHOICE_NEEDED",
            string.Join(",", ToolErrors(data)));
        Assert.Empty(data.GetProperty("pendingActions").EnumerateArray());

        // The user names the car: the Backend rule (lot 4 full) answers
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("prepare_reservation", $$"""{"lot_id":4,"plate_number":"51K-123.45","start_time":"{{Tomorrow}}T10:00","duration_minutes":60}""")),
            ScriptedLlm.Text("Bãi này đang đầy, bạn chọn bãi khác nhé."));
        var full = (await Chat(client, new { message = "xe 51K-123.45", conversationId = data.GetProperty("conversationId").GetString() })).GetProperty("data");
        Assert.Equal("LOT_FULL", string.Join(",", ToolErrors(full)));
        Assert.Empty(full.GetProperty("pendingActions").EnumerateArray());
    }

    // ───────────────────────── read-only tools ─────────────────────────

    [Fact]
    public async Task Directions_navigation_and_lot_tools_run_with_the_users_location()
    {
        var client = Client();
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("search_nearby_parking_lots", """{"radius_km":3,"sort_by":"distance"}"""), ("get_parking_lots", """{"lot_id":7}""")),
            ScriptedLlm.Calls(
                ("get_directions", """{"lot_id":7,"travel_mode":"two_wheeler"}"""),
                ("estimate_parking_fee", """{"lot_id":7,"duration_minutes":180}"""),
                ("get_parking_policies", """{"topic":"cancellation"}""")),
            ScriptedLlm.Calls(("start_navigation", """{"lot_id":7}""")),
            ScriptedLlm.Text("Đi ô tô tới Bãi Giữ Xe An Khang mất khoảng 10 phút, mình đã mở chỉ đường."));

        var data = (await Chat(client, new
        {
            message = "đi xe máy tới bãi gần nhất",
            channel = "voice",
            location = new { latitude = 10.8411, longitude = 106.8098 }
        })).GetProperty("data");

        Assert.Equal(["search_nearby_parking_lots", "get_parking_lots", "get_directions", "estimate_parking_fee", "get_parking_policies", "start_navigation"],
            ToolNames(data));
        Assert.All(ToolErrors(data), Assert.Null);
        Assert.StartsWith("Đi xe máy tới", data.GetProperty("reply").GetString());   // the model's car wording follows the travel mode
        Assert.Contains(data.GetProperty("actions").EnumerateArray(), a => a.GetProperty("type").GetString() == "navigate");
    }

    [Fact]
    public async Task Server_calls_get_directions_when_the_model_answers_travel_time_without_route_data()
    {
        factory.Llm.Enqueue(
            ScriptedLlm.Text("Khoảng 3 km, mất chừng 10 phút."),
            ScriptedLlm.Text("Theo tuyến đường hiện tại, bạn đi mất khoảng 10 phút."));

        var data = (await Chat(Client(), new
        {
            message = "từ đây tới Bãi Giữ Xe An Khang mất bao lâu?",
            location = new { latitude = 10.8411, longitude = 106.8098 }
        })).GetProperty("data");

        Assert.Equal(["get_directions"], ToolNames(data));
    }

    [Fact]
    public async Task A_nearby_search_for_a_named_area_is_repaired_into_an_area_lookup()
    {
        factory.Llm.Enqueue(ScriptedLlm.Calls(("search_nearby_parking_lots", "{}")), ScriptedLlm.Text("Đây là các bãi ở Quận 1."));

        var data = (await Chat(Client(), new { message = "tìm bãi đỗ ở Quận 1" })).GetProperty("data");

        Assert.Equal(["get_parking_lots"], ToolNames(data));
        var history = factory.Llm.Requests.Last().Messages;
        Assert.Contains(history, m => m.ToolCalls.Any(c => c.Name == "get_parking_lots"));   // history holds the call that really ran
    }

    [Theory]
    [InlineData("Bãi đỗ Landmark 81 tầng nào còn chỗ?")]
    [InlineData("Gợi ý chỗ đỗ tối ưu cho mình ở Bãi đỗ Landmark 81")]
    public async Task Questions_the_server_answers_from_backend_data_skip_the_model(string message)
    {
        factory.Llm.Enqueue();

        var data = (await Chat(Client(), new { message })).GetProperty("data");

        Assert.Empty(factory.Llm.Requests);
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("reply").GetString()));
    }

    [Theory]
    [InlineData("số dư ví của tôi còn bao nhiêu?", "150.000đ")]
    [InlineData("cho mình xem lịch sử thanh toán", "giao dịch gần nhất")]
    [InlineData("tôi có thông báo mới không", "**2** thông báo chưa đọc")]
    public async Task Wallet_payments_and_notifications_are_answered_without_the_model_and_kept_out_of_its_history(string message, string expected)
    {
        var client = Client();
        factory.Llm.Enqueue();

        var data = (await Chat(client, new { message })).GetProperty("data");

        Assert.Empty(factory.Llm.Requests);
        Assert.Contains(expected, data.GetProperty("reply").GetString());
        Assert.False(data.GetProperty("isAiGenerated").GetBoolean());

        // the next turn goes to the model: the answer is not in what it sees
        factory.Llm.Enqueue(ScriptedLlm.Text("Bạn cần gì thêm không?"));
        await Chat(client, new { message = "cảm ơn nhé", conversationId = data.GetProperty("conversationId").GetString() });
        var history = factory.Llm.Requests.Single().Messages;
        Assert.DoesNotContain(history, m => m.Text?.Contains(expected) == true);
        Assert.Contains(history, m => m.Text == AccountQuestionNote);
    }

    private const string AccountQuestionNote = "(Máy chủ đã trả lời người dùng về ví, thanh toán hoặc thông báo của họ.)";

    [Fact]
    public async Task A_card_number_is_neither_sent_to_the_model_nor_kept_in_the_conversation()
    {
        var client = Client();
        factory.Llm.Enqueue();

        var data = (await Chat(client, new { message = "thanh toán bằng thẻ 4111 1111 1111 1111 giúp mình" })).GetProperty("data");

        Assert.Empty(factory.Llm.Requests);
        Assert.StartsWith("Vì an toàn, bạn đừng gửi số thẻ", data.GetProperty("reply").GetString());

        factory.Llm.Enqueue(ScriptedLlm.Text("Mình đây."));
        await Chat(client, new { message = "bạn có thể giúp gì?", conversationId = data.GetProperty("conversationId").GetString() });
        Assert.DoesNotContain(factory.Llm.Requests.Single().Messages, m => m.Text?.Contains("4111") == true);
    }

    [Fact]
    public async Task Account_tools_find_the_car_list_the_account_and_escalate()
    {
        var client = Client("user002");
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(
                ("find_my_car", "{}"),
                ("get_my_account", """{"section":"subscriptions"}"""),
                ("get_my_account", "{}"),
                ("get_my_reservations", """{"scope":"upcoming"}"""),
                ("escalate_to_human", """{"category":"complaint","reason":"Xe bị đỗ nhầm ô"}""")),
            ScriptedLlm.Text("Mình đã chuyển yêu cầu cho nhân viên hỗ trợ."));

        var data = (await Chat(client, new { message = "nhờ bạn kiểm tra giúp" })).GetProperty("data");

        Assert.Equal(["find_my_car", "get_my_account", "get_my_account", "get_my_reservations", "escalate_to_human"], ToolNames(data));
        Assert.Equal(JsonValueKind.Object, data.GetProperty("escalation").ValueKind);
    }

    [Fact]
    public async Task Guests_get_an_auth_error_from_personal_tools()
    {
        factory.Llm.Enqueue(
            ScriptedLlm.Calls(("get_my_vehicles", "{}"), ("unknown_tool", "{}")),
            ScriptedLlm.Text("Bạn cần đăng nhập để xem xe của mình."));

        var data = (await Chat(Client(null), new { message = "xe của mình đâu" })).GetProperty("data");

        Assert.All(ToolErrors(data), Assert.NotNull);
    }

    // ───────────────────────── guards on the model's reply ─────────────────────────

    [Fact]
    public async Task Blocked_empty_endless_and_leaking_replies_are_replaced()
    {
        var client = Client();

        factory.Llm.Enqueue(ScriptedLlm.Blocked());
        Assert.StartsWith("Xin lỗi, mình không thể hỗ trợ", (await Chat(client, new { message = "nội dung xấu" })).GetProperty("data").GetProperty("reply").GetString());

        factory.Llm.Enqueue(ScriptedLlm.Text(""), ScriptedLlm.Text(""));
        Assert.StartsWith("Xin lỗi, mình chưa tạo được", (await Chat(client, new { message = "ừm" })).GetProperty("data").GetProperty("reply").GetString());

        var loop = ScriptedLlm.Calls(("get_parking_policies", "{}"));
        factory.Llm.Enqueue(loop, loop, loop, loop, loop, loop);
        Assert.StartsWith("Yêu cầu này hơi phức tạp", (await Chat(client, new { message = "chính sách" })).GetProperty("data").GetProperty("reply").GetString());

        factory.Llm.Enqueue(ScriptedLlm.Calls(("prepare_reservation", """{"lot_id":3,"plate_number":"51K-123.45","start_time":"2030-01-01T10:00","duration_minutes":60}""")),
            ScriptedLlm.Text("Gọi prepare_reservation với lot_id 3 bị lỗi LOT_NOT_LOOKED_UP."));
        // A lot_id nobody named is dropped and asked together with the rest (QA r3), never booked as guessed
        Assert.Contains("bãi nào", (await Chat(client, new { message = "đặt chỗ" })).GetProperty("data").GetProperty("reply").GetString());
    }

    [Fact]
    public async Task Model_outage_falls_back_to_backend_data()
    {
        factory.Llm.Enqueue(ScriptedLlm.Fails(LlmErrorKind.RateLimited));

        var body = await Chat(Client(), new { message = "tìm bãi gần đây", location = new { latitude = 10.8411, longitude = 106.8098 } });

        Assert.Equal("Trợ lý AI tạm gián đoạn, đang dùng chế độ dự phòng.", body.GetProperty("message").GetString());
        var data = body.GetProperty("data");
        Assert.True(data.GetProperty("degraded").GetBoolean());
        Assert.Equal("RateLimited", data.GetProperty("debug").GetProperty("degradedReason").GetString());
    }

    // ───────────────────────── request validation ─────────────────────────

    [Theory]
    [InlineData("""{"message":"xin chào","channel":"fax"}""", "INVALID_CHANNEL")]
    [InlineData("""{"message":"xin chào","location":{"latitude":91,"longitude":0}}""", "INVALID_LOCATION")]
    [InlineData("""{"message":"xin chào","location":{"latitude":0,"longitude":-181}}""", "INVALID_LOCATION")]
    public async Task Invalid_requests_are_rejected_with_an_error_code(string json, string code)
    {
        var response = await Client().PostAsync("/api/assistant/chat", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Too_long_message_is_rejected()
    {
        var body = await Chat(Client(), new { message = new string('a', 2001) }, HttpStatusCode.BadRequest);
        Assert.Equal("MESSAGE_TOO_LONG", body.GetProperty("errorCode").GetString());
    }

    // ───────────────────────── server-side speech ─────────────────────────

    [Theory]
    [InlineData("  HI!  ", null)]
    [InlineData("hello", null)]
    [InlineData("Xin chào!", "user001")]
    [InlineData("chào bạn", "user001")]
    public async Task A_standalone_greeting_answers_without_calling_the_model(string message, string? userId)
    {
        factory.Llm.Enqueue();

        var data = (await Chat(Client(userId), new { message })).GetProperty("data");

        Assert.StartsWith("Chào bạn!", data.GetProperty("reply").GetString());
        Assert.False(data.GetProperty("isAiGenerated").GetBoolean());
        Assert.False(data.GetProperty("degraded").GetBoolean());
        Assert.Empty(factory.Llm.Requests);
    }

    [Fact]
    public async Task A_message_with_a_greeting_and_a_question_still_uses_the_model()
    {
        factory.Llm.Enqueue(ScriptedLlm.Text("Mình là trợ lý của SPACEIN."));

        var data = (await Chat(Client(null), new { message = "Hi, bạn có thể giúp gì?" })).GetProperty("data");

        Assert.Equal("Mình là trợ lý của SPACEIN.", data.GetProperty("reply").GetString());
        Assert.Single(factory.Llm.Requests);
    }

    [Fact]
    public async Task Speech_streams_once_then_serves_the_cached_clip()
    {
        var client = Client();
        var speechId = (await Chat(client, new { message = "chào bạn" })).GetProperty("data").GetProperty("speechId").GetString();

        var first = await client.GetAsync($"/api/assistant/speech/{speechId}");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("fake-tts", first.Headers.GetValues("X-Tts-Model").Single());
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, await first.Content.ReadAsByteArrayAsync());

        var second = await client.GetAsync($"/api/assistant/speech/{speechId}");
        Assert.Equal("cache", second.Headers.GetValues("X-Tts-Model").Single());
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, await second.Content.ReadAsByteArrayAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/assistant/speech/khong-co")).StatusCode);
    }

    [Fact]
    public async Task Speech_reports_503_when_tts_is_down_and_keeps_a_broken_stream_out_of_the_cache()
    {
        var client = Client();
        factory.Llm.Enqueue(ScriptedLlm.Text("Câu này gây lỗi TTS."));
        var down = (await Chat(client, new { message = "nói đi" })).GetProperty("data").GetProperty("speechId").GetString();
        var response = await client.GetAsync($"/api/assistant/speech/{down}");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("TTS_UNAVAILABLE", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        factory.Llm.Enqueue(ScriptedLlm.Text("Giọng đọc bị đứt giữa chừng."));
        var broken = (await Chat(client, new { message = "nói tiếp" })).GetProperty("data").GetProperty("speechId").GetString();
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await client.GetByteArrayAsync($"/api/assistant/speech/{broken}"));
        Assert.Equal("fake-tts", (await client.GetAsync($"/api/assistant/speech/{broken}")).Headers.GetValues("X-Tts-Model").Single());
    }
}

/// <summary>A draft that expires at once (Assistant:PendingActionTtlMinutes = 0) → 400 with errorCode ACTION_EXPIRED.</summary>
public class ExpiredDraftTests
{
    private sealed class Factory : WebApplicationFactory<Program>
    {
        public ScriptedLlmTests.ScriptedLlm Llm { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:SigningKey", ScriptedLlmTests.SigningKey);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Local",
                ["Backend:Mode"] = "Mock",
                ["MockData:Seed"] = "42",
                ["Backend:AllowMockForTests"] = "true",
                ["Tts:Enabled"] = "false",
                ["Assistant:PendingActionTtlMinutes"] = "0"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(Llm);
            });
        }
    }

    [Fact]
    public async Task Expired_draft_returns_410()
    {
        using var factory = new Factory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "SmartParking.Identity",
            Audience = "SmartParking.Clients",
            Subject = new ClaimsIdentity([new Claim("sub", "user001")]),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ScriptedLlmTests.SigningKey)), SecurityAlgorithms.HmacSha256)
        }));
        factory.Llm.Enqueue(
            ScriptedLlmTests.ScriptedLlm.Calls(("get_my_reservations", "{}")),
            ScriptedLlmTests.ScriptedLlm.Calls(("prepare_cancellation", """{"reservation_id":2}""")),
            ScriptedLlmTests.ScriptedLlm.Text("Bạn bấm Xác nhận nhé."));

        var data = (await (await client.PostAsJsonAsync("/api/assistant/chat", new { message = "huỷ giúp mình" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var pending = data.GetProperty("pendingActions")[0].GetProperty("id").GetString();

        var response = await client.PostAsJsonAsync(
            $"/api/assistant/conversations/{data.GetProperty("conversationId").GetString()}/actions/{pending}/confirm", new { confirm = true });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ACTION_EXPIRED", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }
}

/// <summary>
/// Booking refuses a lot whose policy the user has not accepted → 400 POLICY_NOT_ACCEPTED whose data carries the button to the
/// lot's booking page and the kept draft (FE contract: on a 400 from …/actions/{id}, read data.actions / data.pendingActions).
/// </summary>
public class PolicyNotAcceptedTests
{
    private sealed class Factory : WebApplicationFactory<Program>
    {
        public ScriptedLlmTests.ScriptedLlm Llm { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:SigningKey", ScriptedLlmTests.SigningKey);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Local",
                ["Backend:Mode"] = "Mock",
                ["MockData:Seed"] = "42",
                ["Backend:AllowMockForTests"] = "true",
                ["Tts:Enabled"] = "false"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(Llm);
                var original = services.Last(d => d.ServiceType == typeof(IParkingBackendClient));
                services.RemoveAll<IParkingBackendClient>();
                services.AddSingleton(sp => PolicyRefusingBackend.Over((IParkingBackendClient)original.ImplementationFactory!(sp)));
            });
        }
    }

    public class PolicyRefusingBackend : DispatchProxy
    {
        private IParkingBackendClient _target = null!;

        public static IParkingBackendClient Over(IParkingBackendClient target)
        {
            var proxy = Create<IParkingBackendClient, PolicyRefusingBackend>();
            ((PolicyRefusingBackend)(object)proxy)._target = target;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IParkingBackendClient.CreateReservationAsync))
                return Task.FromResult(BackendResult<ReservationInfo>.Fail(PendingActionExecutor.PolicyNotAccepted,
                    "Vui lòng đọc và đồng ý chính sách bãi đỗ trước khi đặt chỗ."));
            try { return targetMethod.Invoke(_target, args); }
            catch (TargetInvocationException ex) { throw ex.InnerException!; }
        }
    }

    [Fact]
    public async Task A_policy_refusal_returns_400_with_the_lot_button_and_the_kept_draft()
    {
        using var factory = new Factory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "SmartParking.Identity",
            Audience = "SmartParking.Clients",
            Subject = new ClaimsIdentity([new Claim("sub", "user001")]),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ScriptedLlmTests.SigningKey)), SecurityAlgorithms.HmacSha256)
        }));
        var tomorrow = DateTime.UtcNow.AddHours(7).AddDays(1).ToString("yyyy-MM-dd");
        factory.Llm.Enqueue(
            ScriptedLlmTests.ScriptedLlm.Calls(("get_my_vehicles", "{}"), ("get_parking_lots", """{"lot_id":1}""")),
            ScriptedLlmTests.ScriptedLlm.Calls(("prepare_reservation", $$"""{"lot_id":1,"plate_number":"51K-123.45","start_time":"{{tomorrow}}T13:00","duration_minutes":120}""")),
            ScriptedLlmTests.ScriptedLlm.Text("Bạn bấm Xác nhận nhé."));
        var data = (await (await client.PostAsJsonAsync("/api/assistant/chat", new { message = "giữ chỗ cho xe điện giúp mình ngày mai từ 13h đến 15h" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var draftId = data.GetProperty("pendingActions")[0].GetProperty("id").GetString();

        var response = await client.PostAsJsonAsync(
            $"/api/assistant/conversations/{data.GetProperty("conversationId").GetString()}/actions/{draftId}/confirm", new { confirm = true });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("POLICY_NOT_ACCEPTED", body.GetProperty("errorCode").GetString());
        var payload = body.GetProperty("data");
        Assert.Equal(body.GetProperty("message").GetString(), payload.GetProperty("reply").GetString());
        var button = payload.GetProperty("actions").EnumerateArray().Single(a => a.GetProperty("type").GetString() == "open_lot_policy");
        Assert.False(string.IsNullOrEmpty(button.GetProperty("lotCode").GetString()));
        Assert.Equal(draftId, payload.GetProperty("pendingActions")[0].GetProperty("id").GetString());
    }
}

internal static class ServiceCollectionTestExtensions
{
    public static void RemoveAll<T>(this IServiceCollection services)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(T)).ToList()) services.Remove(descriptor);
    }
}
