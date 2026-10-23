using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartParking.Assistant.Application.Abstractions.Backend;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// The Backend refuses the user's session → the chat answers 401 SESSION_EXPIRED (not 200 with "try again later"),
/// so the frontend refreshes the token and resends the question.
/// </summary>
public class SessionExpiredTests(SessionExpiredTests.Factory factory) : IClassFixture<SessionExpiredTests.Factory>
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
                ["RateLimiting:AnonymousPermitPerMinute"] = "1000"
            }));
            builder.ConfigureTestServices(services =>
                services.AddSingleton(DispatchProxy.Create<IParkingBackendClient, ExpiredSessionBackend>()));
        }
    }

    /// <summary>Every Backend call fails the way HybridParkingBackendClient does when the Backend answers 401 to the user's JWT.</summary>
    public class ExpiredSessionBackend : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new BackendSessionExpiredException();
    }

    [Fact]
    public async Task Chat_answers_401_session_expired_when_the_backend_refuses_the_session()
    {
        // Act: a question the server answers from Backend data (the slot suggestion reads the lots)
        var response = await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat",
            new { message = "Gợi ý chỗ đỗ tối ưu cho mình ở Bãi xe nhiều tầng A" });

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("SESSION_EXPIRED", body.GetProperty("errorCode").GetString());
    }
}
