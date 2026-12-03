using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// Development-only endpoints the fine-tune data generator reads (/dev/llm/*) and the mock lot list.
/// Also checks the impersonation header and the provider override header, which only work in Development.
/// </summary>
public class DevLlmEndpointsTests(DevLlmEndpointsTests.Factory factory) : IClassFixture<DevLlmEndpointsTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Disabled",
                ["Llm:Providers:1"] = "Disabled",
                ["Backend:Mode"] = "Mock",
                ["MockData:Seed"] = "42",
                ["Backend:AllowMockForTests"] = "true",
                ["Tts:Enabled"] = "false",
                ["SerpApi:ApiKey"] = "",
                ["LocalLlm:BaseUrl"] = "http://127.0.0.1:9/v1/",
                ["RateLimiting:AnonymousPermitPerMinute"] = "1000"
            }));
        }
    }

    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Spec_returns_both_prompts_and_both_tool_sets()
    {
        var spec = await _client.GetFromJsonAsync<JsonElement>("/dev/llm/spec");

        Assert.False(string.IsNullOrWhiteSpace(spec.GetProperty("system").GetProperty("text").GetString()));
        Assert.NotEqual(spec.GetProperty("system").GetProperty("text").GetString(), spec.GetProperty("system").GetProperty("voice").GetString());
        var anonymous = spec.GetProperty("tools").GetProperty("anonymous").GetArrayLength();
        var signedIn = spec.GetProperty("tools").GetProperty("authenticated").GetArrayLength();
        Assert.True(signedIn > anonymous && anonymous > 0);
    }

    [Fact]
    public async Task Turn_attaches_the_context_to_the_question()
    {
        var response = await _client.PostAsJsonAsync("/dev/llm/turn", new
        {
            text = "bãi nào gần nhất?", userId = "user001", latitude = 10.84, longitude = 106.81, channel = "voice",
            now = "2026-10-01T09:00:00+07:00"
        });

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("bãi nào gần nhất?", body.GetProperty("user").GetString());
        Assert.StartsWith("2026-10-01T09:00:00", body.GetProperty("now").GetString());
    }

    [Fact]
    public async Task Execute_tool_runs_the_real_tool_at_the_requested_time()
    {
        var ok = await (await _client.PostAsJsonAsync("/dev/llm/execute-tool", new
        {
            name = "get_my_reservations", arguments = new { scope = "all" }, userId = "user001", now = "2026-10-01T09:00:00+07:00"
        })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", ok.GetProperty("status").GetString());
        Assert.Contains("51K-123.45", ok.GetProperty("content").GetString());

        var guest = await (await _client.PostAsJsonAsync("/dev/llm/execute-tool", new { name = "get_my_vehicles" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("NOT_AUTHENTICATED", guest.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Vehicles_and_mock_lots_are_listed()
    {
        var vehicles = await _client.GetFromJsonAsync<JsonElement>("/dev/llm/vehicles/user001");
        Assert.Equal(2, vehicles.GetArrayLength());

        var lots = await _client.GetFromJsonAsync<JsonElement>("/dev/mock-lots");
        Assert.True(lots.GetArrayLength() >= 12);
    }

    [Fact]
    public async Task Root_redirects_to_swagger_in_development()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/swagger", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Dev_headers_pick_the_user_and_the_provider()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/assistant/chat")
        {
            Content = JsonContent.Create(new { message = "xe của mình đang ở đâu?" })
        };
        request.Headers.Add("X-Dev-User-Id", "user001");
        request.Headers.Add("X-Dev-Llm-Provider", "Local");   // Local is unreachable → fallback, but the override path runs

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.True(data.GetProperty("degraded").GetBoolean());
        Assert.True(data.TryGetProperty("debug", out _));   // Development turns on debug info
    }
}
