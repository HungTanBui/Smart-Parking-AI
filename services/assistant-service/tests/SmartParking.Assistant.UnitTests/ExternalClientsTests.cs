using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions.Directions;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure.Configuration;
using SmartParking.Assistant.Infrastructure.Directions;
using SmartParking.Assistant.Infrastructure.Llm;

namespace SmartParking.Assistant.UnitTests;

/// <summary>Replies (or failures) queued for an HttpClient; records each request and its body.</summary>
internal sealed class FakeHttp(params Func<HttpRequestMessage, HttpResponseMessage>[] replies) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Seen { get; } = [];

    public static Func<HttpRequestMessage, HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        _ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static Func<HttpRequestMessage, HttpResponseMessage> Throws(Exception ex) => _ => throw ex;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Seen.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
        return replies[Seen.Count - 1](request);
    }
}

/// <summary>The OpenAI-compatible adapter (Ollama/vLLM): request shape, reply parsing and error mapping – no model server needed.</summary>
public class OpenAiCompatibleLlmClientTests
{
    private static OpenAiCompatibleLlmClient Client(FakeHttp http, LocalLlmOptions? options = null) => new(
        new HttpClient(http) { BaseAddress = new Uri("http://llm.test/v1/") },
        Options.Create(options ?? new LocalLlmOptions { BaseUrl = "http://llm.test/v1/", Model = "qwen" }),
        NullLogger<OpenAiCompatibleLlmClient>.Instance);

    private static string Completion(string message, string finish = "stop") =>
        $$"""{"model":"qwen-ft","choices":[{"message":{{message}},"finish_reason":"{{finish}}"}]}""";

    [Fact]
    public async Task Payload_carries_history_tools_turn_context_key_and_extra_body()
    {
        var http = new FakeHttp(FakeHttp.Json(Completion("""{"role":"assistant","content":"ok"}""")));
        var client = Client(http, new LocalLlmOptions
        {
            BaseUrl = "http://llm.test/v1/", Model = "qwen", ApiKey = "test-key",
            ExtraBodyJson = """{"chat_template_kwargs":{"enable_thinking":false}}"""
        });
        var call = new LlmToolCall("c1", "get_parking_lots", new JsonObject { ["lot_id"] = 1 });
        var request = new LlmRequest("hệ thống",
        [
            LlmMessage.User("câu cũ"),
            new LlmMessage { Role = LlmRole.Assistant, ToolCalls = [call] },
            LlmMessage.ToolResultFor(call, new JsonObject { ["status"] = "ok", ["name"] = "Bãi Tao Đàn" }),
            LlmMessage.Assistant("trả lời cũ"),
            LlmMessage.User("câu mới")
        ],
        [new LlmToolDeclaration("get_parking_lots", "tra bãi", null)],
        "# Bối cảnh\nGiờ: 9:00");

        await client.GenerateAsync(request, CancellationToken.None);

        var (sent, body) = http.Seen.Single();
        Assert.Equal("Bearer", sent.Headers.Authorization?.Scheme);
        var payload = JsonNode.Parse(body!)!.AsObject();
        var messages = payload["messages"]!.AsArray();
        Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal("câu cũ", messages[1]!["content"]!.GetValue<string>());                         // context only on the LAST question
        Assert.Equal("""{"lot_id":1}""", messages[2]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        Assert.Contains("Bãi Tao Đàn", messages[3]!["content"]!.GetValue<string>());                    // Vietnamese kept as is
        Assert.StartsWith("# Bối cảnh", messages[5]!["content"]!.GetValue<string>());
        Assert.EndsWith("câu mới", messages[5]!["content"]!.GetValue<string>());
        Assert.Equal("auto", payload["tool_choice"]!.GetValue<string>());
        Assert.Equal("object", payload["tools"]![0]!["function"]!["parameters"]!["type"]!.GetValue<string>());
        Assert.False(payload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Tool_calls_are_parsed_whatever_shape_the_server_uses()
    {
        var http = new FakeHttp(FakeHttp.Json(Completion("""
            {"role":"assistant","content":"<think>suy nghĩ</think>  Đây ","tool_calls":[
              {"id":"a","function":{"name":"get_parking_lots","arguments":"{\"lot_id\":3}"}},
              {"function":{"name":"get_my_vehicles","arguments":{"plate_number":"51K"}}},
              {"id":"","function":{"name":"find_my_car","arguments":"{không phải json"}},
              {"id":"x","function":{"name":"get_parking_policies","arguments":""}},
              {"id":"y","function":{"name":"","arguments":"{}"}}
            ]}
            """, "tool_calls")));

        var response = await Client(http).GenerateAsync(new LlmRequest("s", [LlmMessage.User("hi")], []), CancellationToken.None);

        Assert.Equal("Đây", response.Text);
        Assert.Equal("local:qwen-ft", response.Model);
        Assert.Equal("tool_calls", response.FinishReason);
        Assert.Equal(["a", "call_1", "call_2", "x"], response.ToolCalls.Select(c => c.Id));
        Assert.Equal(3, response.ToolCalls[0].Arguments["lot_id"]!.GetValue<int>());
        Assert.Equal("51K", response.ToolCalls[1].Arguments["plate_number"]!.GetValue<string>());
        Assert.Empty(response.ToolCalls[2].Arguments);
        Assert.Empty(response.ToolCalls[3].Arguments);
        Assert.Null(JsonNode.Parse(http.Seen[0].Body!)!["tools"]);   // no tools → no tool_choice either
    }

    [Fact]
    public async Task Content_filter_marks_the_reply_as_blocked_and_empty_text_stays_empty()
    {
        var http = new FakeHttp(FakeHttp.Json(Completion("""{"role":"assistant","content":""}""", "content_filter")));
        var response = await Client(http).GenerateAsync(new LlmRequest("s", [LlmMessage.User("x")], []), CancellationToken.None);
        Assert.True(response.IsBlocked);
        Assert.Equal("", response.Text);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"model 'qwen' not found"}}""", LlmErrorKind.ModelUnavailable, "not found")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"bad"}""", LlmErrorKind.BadRequest, "bad")]
    [InlineData(HttpStatusCode.TooManyRequests, "chậm lại", LlmErrorKind.RateLimited, "chậm lại")]
    [InlineData(HttpStatusCode.Unauthorized, "{}", LlmErrorKind.NotConfigured, "{}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "[1,2]", LlmErrorKind.Unavailable, "[1,2]")]
    public async Task Http_errors_map_to_error_kinds(HttpStatusCode status, string body, LlmErrorKind kind, string detail)
    {
        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            Client(new FakeHttp(FakeHttp.Json(body, status))).GenerateAsync(new LlmRequest("s", [], []), CancellationToken.None));
        Assert.Equal(kind, ex.Kind);
        Assert.Equal((int)status, ex.StatusCode);
        Assert.Contains(detail, ex.Message);
    }

    [Fact]
    public async Task Long_error_bodies_are_truncated()
    {
        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            Client(new FakeHttp(FakeHttp.Json(new string('x', 1000), HttpStatusCode.BadGateway))).GenerateAsync(new LlmRequest("s", [], []), CancellationToken.None));
        Assert.True(ex.Message.Length < 400);
    }

    [Theory]
    [InlineData("không phải json")]
    [InlineData("[1]")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"text":"cũ"}]}""")]
    public async Task Unreadable_replies_are_invalid_responses(string body)
    {
        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            Client(new FakeHttp(FakeHttp.Json(body))).GenerateAsync(new LlmRequest("s", [], []), CancellationToken.None));
        Assert.Equal(LlmErrorKind.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task Timeouts_and_unreachable_servers_are_reported()
    {
        var timeout = await Assert.ThrowsAsync<LlmException>(() =>
            Client(new FakeHttp(FakeHttp.Throws(new TaskCanceledException()))).GenerateAsync(new LlmRequest("s", [], []), CancellationToken.None));
        Assert.Equal(LlmErrorKind.Timeout, timeout.Kind);

        var down = await Assert.ThrowsAsync<LlmException>(() =>
            Client(new FakeHttp(FakeHttp.Throws(new HttpRequestException("refused")))).GenerateAsync(new LlmRequest("s", [], []), CancellationToken.None));
        Assert.Equal(LlmErrorKind.Unavailable, down.Kind);
    }

    [Fact]
    public async Task Health_check_reports_every_state()
    {
        Assert.Equal("ready", (await Client(new FakeHttp(FakeHttp.Json("""{"data":[{"id":"qwen:latest"}]}"""))).CheckAsync(CancellationToken.None)).State);
        Assert.Equal("model_missing", (await Client(new FakeHttp(FakeHttp.Json("""{"data":[{"id":"llama"}]}"""))).CheckAsync(CancellationToken.None)).State);
        Assert.Equal("error", (await Client(new FakeHttp(FakeHttp.Json("{}", HttpStatusCode.InternalServerError))).CheckAsync(CancellationToken.None)).State);
        Assert.Equal("offline", (await Client(new FakeHttp(FakeHttp.Throws(new HttpRequestException()))).CheckAsync(CancellationToken.None)).State);
        Assert.Equal("offline", (await Client(new FakeHttp(FakeHttp.Json("không phải json"))).CheckAsync(CancellationToken.None)).State);

        var unconfigured = Client(new FakeHttp(), new LocalLlmOptions { BaseUrl = "", Model = "qwen", ExtraBodyJson = "{hỏng" });
        Assert.False(unconfigured.IsConfigured);
        Assert.Equal("not_configured", (await unconfigured.CheckAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task Health_check_propagates_caller_cancellation_but_reports_timeout_as_offline()
    {
        var timeout = Client(new FakeHttp(FakeHttp.Throws(new OperationCanceledException())));
        Assert.Equal("offline", (await timeout.CheckAsync(CancellationToken.None)).State);

        using var cts = new CancellationTokenSource();
        var cancelled = Client(new FakeHttp(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.CheckAsync(cts.Token));
        Assert.True(cts.IsCancellationRequested);
        Assert.True(error.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public void Shared_format_helpers_match_the_finetune_data()
    {
        Assert.Equal("chào", OpenAiCompatibleLlmClient.FormatUserTurn(null, "chào"));
        Assert.Equal("{}", OpenAiCompatibleLlmClient.SerializeToolResult(null));
        var tool = OpenAiCompatibleLlmClient.ToOpenAiTool(new LlmToolDeclaration("t", "d", new JsonObject { ["type"] = "object" }));
        Assert.Equal("function", tool["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Covers_metadata_exact_model_health_non_object_extra_body_caller_cancellation_and_edge_parsing()
    {
        var http = new FakeHttp(
            FakeHttp.Json("""{"data":[{"id":"qwen"}]}"""),
            FakeHttp.Json("""{"data":[{"id":"qwen2"}]}"""),
            FakeHttp.Json("""{"other":1}"""),
            FakeHttp.Json("""{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"c1","function":{"name":"t","arguments":"[1,2]"}}]}}]}"""),
            FakeHttp.Json("""{"error":{"code":500}}""", HttpStatusCode.Forbidden));
        var client = Client(http, new LocalLlmOptions
        {
            BaseUrl = "http://llm.test/v1/",
            Model = "qwen",
            ApiKey = "",
            ExtraBodyJson = "[1,2]"
        });
        Assert.Equal("Local", client.Name);
        Assert.True(client.IsConfigured);
        Assert.False(Client(new FakeHttp(), new LocalLlmOptions { BaseUrl = "http://llm.test/v1/", Model = "" }).IsConfigured);

        Assert.Equal("ready", (await client.CheckAsync(CancellationToken.None)).State);
        Assert.Equal("model_missing", (await client.CheckAsync(CancellationToken.None)).State);
        Assert.Equal("model_missing", (await client.CheckAsync(CancellationToken.None)).State);

        var toolCall = new LlmToolCall("tc1", "t", new JsonObject());
        var parsed = await client.GenerateAsync(new LlmRequest("s", [LlmMessage.ToolResultFor(toolCall, null)], [], "ctx"), CancellationToken.None);
        Assert.Equal("local:qwen", parsed.Model);
        Assert.Equal("", parsed.Text);
        Assert.Empty(Assert.Single(parsed.ToolCalls).Arguments);
        Assert.Null(http.Seen[3].Request.Headers.Authorization);

        var forbidden = await Assert.ThrowsAsync<LlmException>(() => client.GenerateAsync(new LlmRequest("s", [], []), CancellationToken.None));
        Assert.Equal(LlmErrorKind.NotConfigured, forbidden.Kind);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            Client(new FakeHttp(FakeHttp.Throws(new TaskCanceledException()))).GenerateAsync(new LlmRequest("s", [], []), cts.Token));
    }
}

/// <summary>SerpApi directions: query, parsing of routes/steps/other modes, caching, and every failure → DirectionsUnavailableException.</summary>
public class SerpApiDirectionsClientTests
{
    private const string Directions = """
        {
          "directions": [
            {
              "via": "Xa lộ  Hà Nội", "duration": 1260.4, "distance": 8300, "typical_duration_range": "18–25 phút",
              "extensions": ["Có  trạm thu phí", ""],
              "trips": [
                {"details": [
                  {"title": "Đi về  hướng bắc", "distance": 200, "duration": 60},
                  {"title": "", "distance": 10, "duration": 5},
                  {"title": "Rẽ phải", "distance": 1500, "duration": 240},
                  {"title": "Rẽ trái", "distance": 300, "duration": 60},
                  {"title": "Đi tiếp", "distance": 3000, "duration": 400}
                ]},
                {"details": [
                  {"title": "Vào  cao tốc", "distance": 2000, "duration": 300},
                  {"title": "Ra cao tốc", "distance": 800, "duration": 120},
                  {"title": "Bước thứ bảy", "distance": 100, "duration": 30}
                ]}
              ]
            },
            {"via": "Đường 2", "duration": 1500, "distance": 9000},
            {"via": "Đường 3", "duration": 1600, "distance": 9500},
            {"via": "Đường 4 (bị bỏ)", "duration": 1700, "distance": 9900}
          ],
          "durations": [{"travel_mode": "Two-wheeler", "duration": 1100}, {"travel_mode": "Walking", "duration": 0}]
        }
        """;

    private static readonly GeoPoint Origin = new(10.8411, 106.8098);
    private static readonly GeoPoint Lot = new(10.8438028, 106.7953092);

    private static SerpApiDirectionsClient Client(FakeHttp http, string apiKey = "test-key") => new(
        new HttpClient(http) { BaseAddress = new Uri("https://serp.test/") },
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new SerpApiOptions { ApiKey = apiKey }),
        NullLogger<SerpApiDirectionsClient>.Instance);

    [Fact]
    public async Task Parses_routes_steps_and_other_modes_then_serves_the_cache()
    {
        var http = new FakeHttp(FakeHttp.Json(Directions));
        var client = Client(http);

        var result = await client.GetDirectionsAsync(Origin, Lot, TravelMode.TwoWheeler, CancellationToken.None);

        var url = http.Seen.Single().Request.RequestUri!.Query;
        Assert.Contains("engine=google_maps_directions", url);
        Assert.Contains("travel_mode=9", url);
        Assert.Contains("start_coords=10.8411%2C106.8098", url);
        Assert.Equal(3, result.Routes.Count);
        var route = result.Routes[0];
        Assert.Equal("Xa lộ Hà Nội", route.Via);
        Assert.Equal(1260, route.DurationSeconds);
        Assert.Equal("18–25 phút", route.TypicalDurationRange);
        Assert.Equal(["Có trạm thu phí"], route.Notes);
        Assert.Equal(6, route.Steps.Count);
        Assert.Equal("Đi về hướng bắc", route.Steps[0].Instruction);
        Assert.Null(result.Routes[1].TypicalDurationRange);
        Assert.Equal([new ModeDuration("Two-wheeler", 1100)], result.OtherModes);
        Assert.False(result.FromCache);

        var cached = await client.GetDirectionsAsync(new GeoPoint(10.84112, 106.80981), Lot, TravelMode.TwoWheeler, CancellationToken.None);
        Assert.True(cached.FromCache);
        Assert.Single(http.Seen);
    }

    [Theory]
    [InlineData(TravelMode.Driving, "travel_mode=0")]
    [InlineData(TravelMode.Transit, "travel_mode=3")]
    [InlineData(TravelMode.Walking, "travel_mode=2")]
    public async Task Maps_each_travel_mode(TravelMode mode, string expected)
    {
        var http = new FakeHttp(FakeHttp.Json(Directions));
        await Client(http).GetDirectionsAsync(Origin, Lot, mode, CancellationToken.None);
        Assert.Contains(expected, http.Seen.Single().Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Without_a_key_it_is_not_configured()
    {
        var client = Client(new FakeHttp(), apiKey: " ");
        Assert.False(client.IsConfigured);
        await Assert.ThrowsAsync<DirectionsUnavailableException>(() => client.GetDirectionsAsync(Origin, Lot, TravelMode.Driving, CancellationToken.None));
    }

    public static TheoryData<Func<HttpRequestMessage, HttpResponseMessage>, string> Failures => new()
    {
        { FakeHttp.Json("""{"error":"Invalid API key"}""", HttpStatusCode.Unauthorized), "Invalid API key" },
        { FakeHttp.Json("""{"search_metadata":{}}""", HttpStatusCode.InternalServerError), "HTTP 500" },
        { FakeHttp.Json("""{"error":"quota"}"""), "quota" },
        { FakeHttp.Json("<html>Bad gateway</html>", HttpStatusCode.BadGateway), "HTTP 502" },
        { FakeHttp.Json("""{"error":{"message":"quota"}}"""), "HTTP 200" },
        { FakeHttp.Json("""{"error":42}"""), "HTTP 200" },
        { FakeHttp.Json("""{"error":["quota"]}"""), "HTTP 200" },
        { FakeHttp.Json("[]"), "Invalid SerpApi response" },
        { FakeHttp.Json("{hỏng"), "Could not read" },
        { FakeHttp.Json("""{"directions":[]}"""), "No suitable route" },
        { FakeHttp.Throws(new TaskCanceledException()), "too slowly" },
        { FakeHttp.Throws(new HttpRequestException("dns")), "Could not reach" }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Every_failure_becomes_directions_unavailable(Func<HttpRequestMessage, HttpResponseMessage> reply, string message)
    {
        var ex = await Assert.ThrowsAsync<DirectionsUnavailableException>(() =>
            Client(new FakeHttp(reply)).GetDirectionsAsync(Origin, Lot, TravelMode.Driving, CancellationToken.None));
        Assert.Contains(message, ex.Message);
        Assert.DoesNotContain("test-key", ex.Message);   // the key lives in the URL – never in an error
    }

    [Fact]
    public async Task Propagates_caller_cancellation_misses_cache_on_key_changes_and_parses_sparse_routes()
    {
        var sparseJson = """{"directions":[{"via":123,"duration":"bad","distance":"bad","trips":[{"details":[{"title":null,"distance":10,"duration":5}]}]}]}""";
        var http = new FakeHttp(FakeHttp.Json(sparseJson), FakeHttp.Json(sparseJson), FakeHttp.Json(sparseJson));
        var client = new SerpApiDirectionsClient(
            new HttpClient(http) { BaseAddress = new Uri("https://serp.test/") },
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new SerpApiOptions { ApiKey = "k", Language = "en", Country = "us" }),
            NullLogger<SerpApiDirectionsClient>.Instance);
        Assert.True(client.IsConfigured);

        var r1 = await client.GetDirectionsAsync(Origin, Lot, TravelMode.Driving, CancellationToken.None);
        Assert.Equal("", Assert.Single(r1.Routes).Via);
        Assert.Empty(r1.Routes[0].Steps);
        Assert.Empty(r1.OtherModes);
        Assert.Contains("hl=en", http.Seen[0].Request.RequestUri!.Query);
        Assert.Contains("gl=us", http.Seen[0].Request.RequestUri!.Query);

        // Cache miss on travel mode and on >100m origin change
        await client.GetDirectionsAsync(Origin, Lot, TravelMode.Walking, CancellationToken.None);
        await client.GetDirectionsAsync(new GeoPoint(10.850, 106.8098), Lot, TravelMode.Driving, CancellationToken.None);
        Assert.Equal(3, http.Seen.Count);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            Client(new FakeHttp(FakeHttp.Throws(new TaskCanceledException()))).GetDirectionsAsync(Origin, Lot, TravelMode.Driving, cts.Token));
    }
}
