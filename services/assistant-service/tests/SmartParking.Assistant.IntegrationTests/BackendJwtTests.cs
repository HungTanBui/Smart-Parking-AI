using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// Token identical to the Backend Identity service (JwtProvider, 11/10/2026): HS256, issuer SmartParking.Identity,
/// audience SmartParking.Clients, sub = the user's Guid.
/// </summary>
public class BackendJwtTests(BackendJwtTests.Factory factory) : IClassFixture<BackendJwtTests.Factory>
{
    private const string SigningKey = "test-only-signing-key-at-least-32-bytes-long!!";

    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:SigningKey", SigningKey);   // Program reads Jwt while building the host – must be set before Build
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Disabled",
                ["Llm:Providers:1"] = "Disabled",
                ["Tts:Enabled"] = "false",
                ["RateLimiting:AnonymousPermitPerMinute"] = "1000"
            }));
        }
    }

    // Confirming a draft needs sign-in: guest → 401, signed in but the conversation doesn't exist → 404.
    [Theory]
    [InlineData(SigningKey, "SmartParking.Identity", HttpStatusCode.NotFound)]
    [InlineData("another-key-that-is-also-32-bytes-long!!", "SmartParking.Identity", HttpStatusCode.Unauthorized)]
    [InlineData(SigningKey, "someone-else", HttpStatusCode.Unauthorized)]
    public async Task Accepts_only_tokens_signed_by_the_identity_service(string key, string issuer, HttpStatusCode expected)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, issuer));

        var response = await client.PostAsJsonAsync("/api/assistant/conversations/khong-co/actions/abc/confirm", new { confirm = true });

        Assert.Equal(expected, response.StatusCode);
    }

    // A rejected token must not silently downgrade a signed-in user to a guest: 401 so the frontend refreshes it.
    [Theory]
    [InlineData("another-key-that-is-also-32-bytes-long!!", 10)]
    [InlineData(SigningKey, -10)]
    public async Task Chat_answers_401_session_expired_for_a_rejected_token(string key, int expiresInMinutes)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token(key, "SmartParking.Identity", expiresInMinutes));

        var response = await client.PostAsJsonAsync("/api/assistant/chat", new { message = "" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("SESSION_EXPIRED", body.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Chat_still_serves_guests_without_a_token()
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/api/assistant/chat", new { message = "" });

        // An empty message is refused by validation, not by authentication
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static string Token(string key, string issuer, int expiresInMinutes = 10) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = issuer,
        Audience = "SmartParking.Clients",
        Subject = new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString()), new Claim("sessionId", Guid.NewGuid().ToString())]),
        NotBefore = DateTime.UtcNow.AddMinutes(Math.Min(0, expiresInMinutes) - 5),
        Expires = DateTime.UtcNow.AddMinutes(expiresInMinutes),
        SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256)
    });
}
