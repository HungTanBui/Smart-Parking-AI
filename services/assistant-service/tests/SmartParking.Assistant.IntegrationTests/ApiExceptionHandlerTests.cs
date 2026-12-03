using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Llm;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// Unhandled Backend exceptions outside tool calls flow through <c>ApiExceptionHandler</c>,
/// mapping rejected requests to 400/429 with their error code and unknown exceptions to a sanitized 500.
/// The turn must reach the model (a working scripted one): with every LLM off the fallback answer swallows Backend failures.
/// </summary>
public class ApiExceptionHandlerTests(ApiExceptionHandlerTests.Factory factory) : IClassFixture<ApiExceptionHandlerTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FaultingBackend BackendProxy { get; } =
            (FaultingBackend)(object)DispatchProxy.Create<IParkingBackendClient, FaultingBackend>();

        public ScriptedLlm Llm { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Local",
                ["Llm:Providers:1"] = "Disabled",
                ["Tts:Enabled"] = "false",
                ["SerpApi:ApiKey"] = "",
                ["RateLimiting:AnonymousPermitPerMinute"] = "1000"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton((IParkingBackendClient)(object)BackendProxy);
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(Llm);
            });
        }
    }

    /// <summary>Answers every turn with plain text, so the turn runs past the model and reaches the server-side guards.</summary>
    public sealed class ScriptedLlm : ILlmClient
    {
        public string Name => "Local";
        public bool IsConfigured => true;

        /// <summary>Set → the next turns fail with it outside any LLM error handling (an unexpected bug).</summary>
        public Func<Exception>? Throw { get; set; }

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct) => Throw is { } fail
            ? Task.FromException<LlmResponse>(fail())
            : Task.FromResult(new LlmResponse { Message = LlmMessage.Assistant("Bạn thử lại sau ít phút nhé."), Model = "local:scripted", FinishReason = "stop" });
    }

    public class FaultingBackend : DispatchProxy
    {
        public Func<Exception>? NextException { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw (NextException?.Invoke() ?? new InvalidOperationException("No exception configured"));
    }

    // A text answer with get_directions on runs the server-side directions guard, which reads the lots outside any tool:
    // a Backend rejection or failure there escapes the turn and must reach ApiExceptionHandler.
    private const string TextQuestion = "Từ đây tới Bãi xe nhiều tầng A bao xa?";

    [Fact]
    public async Task Chat_maps_BackendRejectedException_to_400_with_backend_error_code()
    {
        factory.BackendProxy.NextException = () => new BackendRejectedException("LOT_DISABLED", "Bãi này đang tạm khóa.");

        var response = await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat", new { message = TextQuestion, location = new { latitude = 10.77, longitude = 106.70 } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("LOT_DISABLED", body.GetProperty("errorCode").GetString());
        Assert.Equal("Bãi này đang tạm khóa.", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Chat_maps_BackendRejectedException_with_RATE_LIMITED_to_429()
    {
        factory.BackendProxy.NextException = () => new BackendRejectedException("RATE_LIMITED", "Thao tác quá nhanh.");

        var response = await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat", new { message = TextQuestion, location = new { latitude = 10.77, longitude = 106.70 } });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("RATE_LIMITED", body.GetProperty("errorCode").GetString());
        Assert.Equal("Thao tác quá nhanh.", body.GetProperty("message").GetString());
    }

    // Review 02/12 (C6): a Parking outage in the directions guard no longer fails the turn – the model's answer is kept – so the
    // sanitized 500 is now reached through an unexpected failure the server does not handle (here: the LLM client).
    [Fact]
    public async Task Chat_keeps_the_answer_when_the_directions_guard_cannot_load_lots()
    {
        factory.BackendProxy.NextException = () => new HttpRequestException("Sensitive internal connection failure");

        var response = await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat", new { message = TextQuestion, location = new { latitude = 10.77, longitude = 106.70 } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("Sensitive internal", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_maps_unexpected_exception_to_500_INTERNAL_ERROR_without_leaking_details()
    {
        factory.BackendProxy.NextException = () => new InvalidOperationException("Sensitive internal connection failure");
        factory.Llm.Throw = () => new InvalidOperationException("Sensitive internal connection failure");

        HttpResponseMessage response;
        try { response = await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat", new { message = TextQuestion, location = new { latitude = 10.77, longitude = 106.70 } }); }
        finally { factory.Llm.Throw = null; }

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Sensitive internal", raw);
        using var doc = JsonDocument.Parse(raw);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("INTERNAL_ERROR", doc.RootElement.GetProperty("errorCode").GetString());
    }
}
