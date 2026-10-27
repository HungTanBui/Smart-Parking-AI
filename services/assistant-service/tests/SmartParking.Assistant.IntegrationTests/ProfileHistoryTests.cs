using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Abstractions.Backend;
using SmartParking.Assistant.Application.Llm;

namespace SmartParking.Assistant.IntegrationTests;

/// <summary>
/// The server answers profile questions itself; the answer (name, phone) must not reach the LLM through the history of later turns.
/// </summary>
public class ProfileHistoryTests(ProfileHistoryTests.Factory factory) : IClassFixture<ProfileHistoryTests.Factory>
{
    private const string Phone = "0933445566";

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public ScriptedLlmTests.ScriptedLlm Llm { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:SigningKey", ScriptedLlmTests.SigningKey);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Providers:0"] = "Local",
                ["Llm:Providers:1"] = "Disabled",
                ["Tts:Enabled"] = "false",
                ["SerpApi:ApiKey"] = "",
                ["RateLimiting:AuthenticatedPermitPerMinute"] = "1000"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(Llm);
                services.AddSingleton(DispatchProxy.Create<IParkingBackendClient, ProfileOnlyBackend>());
            });
        }
    }

    /// <summary>The Backend knows only the user's profile; any other call is unexpected in these turns.</summary>
    public class ProfileOnlyBackend : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IParkingBackendClient.GetProfileAsync)
                ? Task.FromResult<UserProfile?>(new UserProfile("Token Check", Phone, "s***@gmail.com"))
                : throw new NotSupportedException(targetMethod?.Name);
    }

    [Fact]
    public async Task The_profile_answer_never_reaches_the_llm_on_later_turns()
    {
        // Arrange
        factory.Llm.Enqueue(ScriptedLlmTests.ScriptedLlm.Text("Không có gì nhé!"));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "SmartParking.Identity",
            Audience = "SmartParking.Clients",
            Subject = new ClaimsIdentity([new Claim("sub", "u-profile")]),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ScriptedLlmTests.SigningKey)), SecurityAlgorithms.HmacSha256)
        }));

        // Act: the server answers the phone question, then the model handles the follow-up
        var first = await (await client.PostAsJsonAsync("/api/assistant/chat", new { message = "SĐT của mình là gì" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var conversationId = first.GetProperty("data").GetProperty("conversationId").GetString();
        await client.PostAsJsonAsync("/api/assistant/chat", new { message = "cảm ơn", conversationId });

        // Assert
        Assert.Contains(Phone, first.GetProperty("data").GetProperty("reply").GetString());
        var request = Assert.Single(factory.Llm.Requests);
        Assert.DoesNotContain(request.Messages, m => (m.Text ?? "").Contains(Phone) || (m.Text ?? "").Contains("Token Check"));
    }
}
