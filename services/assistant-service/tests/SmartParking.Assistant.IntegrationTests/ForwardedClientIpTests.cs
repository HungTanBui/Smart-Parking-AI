using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// Guests are rate limited per client IP. Behind the Gateway every request comes from the Gateway's address,
/// so the client IP must come from X-Forwarded-For, but only when a trusted proxy (Docker network) sent it.
/// </summary>
public class ForwardedClientIpTests(ForwardedClientIpTests.Factory factory) : IClassFixture<ForwardedClientIpTests.Factory>
{
    private const string GatewayIp = "172.18.0.1";      // inside 172.16.0.0/12, the trusted Docker network
    private const string OutsiderIp = "198.51.100.7";   // not a known proxy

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
                ["RateLimiting:AnonymousPermitPerMinute"] = "1"
            }));
            // The in-memory test server has no client socket: take the caller's address from a test header
            builder.ConfigureServices(services => services.AddTransient<IStartupFilter, RemoteIpFromTestHeader>());
        }
    }

    private sealed class RemoteIpFromTestHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                if (IPAddress.TryParse(ctx.Request.Headers["X-Test-Remote-Ip"], out var ip))
                    ctx.Connection.RemoteIpAddress = ip;
                return nextMiddleware(ctx);
            });
            next(app);
        };
    }

    private readonly HttpClient _client = factory.CreateClient();

    // A blank message is rejected cheaply (400), after the rate limiter has counted the request
    private Task<HttpResponseMessage> AskAs(string remoteIp, string? forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/assistant/chat")
        {
            Content = JsonContent.Create(new { message = " " })
        };
        request.Headers.Add("X-Test-Remote-Ip", remoteIp);
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        return _client.SendAsync(request);
    }

    [Fact]
    public async Task Guests_behind_the_gateway_each_get_their_own_limit()
    {
        // Act
        var first = await AskAs(GatewayIp, "203.0.113.1");
        var second = await AskAs(GatewayIp, "203.0.113.2");

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
    }

    [Fact]
    public async Task The_same_guest_behind_the_gateway_is_still_limited()
    {
        // Act
        await AskAs(GatewayIp, "203.0.113.3");
        var again = await AskAs(GatewayIp, "203.0.113.3");

        // Assert
        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
    }

    [Fact]
    public async Task An_untrusted_caller_cannot_dodge_the_limit_with_a_forged_header()
    {
        // Act
        await AskAs(OutsiderIp, "203.0.113.4");
        var forged = await AskAs(OutsiderIp, "203.0.113.5");

        // Assert
        Assert.Equal(HttpStatusCode.TooManyRequests, forged.StatusCode);
    }
}
