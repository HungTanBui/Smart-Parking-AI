using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// Runs the whole HTTP pipeline (Api → Application → Infrastructure with the mock Backend) in memory.
/// Every LLM is off → the assistant always uses fallback mode (SRS §6): stable results, no network, no quota.
/// </summary>
public class AssistantApiTests(AssistantApiTests.Factory factory) : IClassFixture<AssistantApiTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Disabled",
                ["Llm:Providers:1"] = "Disabled",
                ["Tts:Enabled"] = "false",
                ["SerpApi:ApiKey"] = "",
                ["MockData:Seed"] = "42",
                ["Backend:AllowMockForTests"] = "true",
                ["RateLimiting:AnonymousPermitPerMinute"] = "1000"
            }));
        }
    }

    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Health_is_ok()
    {
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Empty_message_is_rejected_with_error_code()
    {
        var response = await _client.PostAsJsonAsync("/api/assistant/chat", new { message = "   " });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("EMPTY_MESSAGE", body.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Malformed_json_returns_400_not_500()
    {
        var response = await _client.PostAsync("/api/assistant/chat",
            new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Chat_without_llm_degrades_to_fallback_with_real_backend_data()
    {
        // Near FPT University HCMC (Tăng Nhơn Phú) – the mock Backend has many lots around here.
        var response = await _client.PostAsJsonAsync("/api/assistant/chat", new
        {
            message = "tìm bãi đỗ xe gần đây",
            location = new { latitude = 10.8411, longitude = 106.8098 }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.True(data.GetProperty("degraded").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("reply").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("conversationId").GetString()));
    }

    [Fact]
    public async Task Deleting_unknown_conversation_returns_404()
    {
        var response = await _client.DeleteAsync("/api/assistant/conversations/khong-ton-tai");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
