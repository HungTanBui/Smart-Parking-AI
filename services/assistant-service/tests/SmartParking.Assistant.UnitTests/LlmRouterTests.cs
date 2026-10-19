using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Llm;

namespace SmartParking.Assistant.UnitTests;

public class LlmRouterTests
{
    private static readonly LlmRequest Request = new("system", [LlmMessage.User("xin chào")], []);

    [Fact]
    public async Task Falls_back_to_next_provider_when_first_fails()
    {
        var local = new FakeLlm("Local", error: new LlmException(LlmErrorKind.Unavailable, "Ollama is not running"));
        var remote = new FakeLlm("Remote", reply: "chào bạn");

        var response = await Router(["Local", "Remote"], local, remote).GenerateAsync(Request, null, CancellationToken.None);

        Assert.Equal("Remote:fake", response.Model);
        Assert.Equal(1, local.Calls);
    }

    [Fact]
    public async Task Skips_providers_that_are_not_configured()
    {
        var local = new FakeLlm("Local", reply: "x", configured: false);
        var remote = new FakeLlm("Remote", reply: "chào bạn");

        await Router(["Local", "Remote"], local, remote).GenerateAsync(Request, null, CancellationToken.None);

        Assert.Equal(0, local.Calls);
    }

    [Fact]
    public async Task Throws_not_configured_when_no_provider_is_available()
    {
        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            Router(["Local"], new FakeLlm("Local", reply: "x", configured: false)).GenerateAsync(Request, null, CancellationToken.None));
        Assert.Equal(LlmErrorKind.NotConfigured, ex.Kind);
    }

    [Fact]
    public async Task Last_provider_error_is_surfaced()
    {
        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            Router(["Remote"], new FakeLlm("Remote", error: new LlmException(LlmErrorKind.RateLimited, "429")))
                .GenerateAsync(Request, null, CancellationToken.None));
        Assert.Equal(LlmErrorKind.RateLimited, ex.Kind);
    }

    private static LlmRouter Router(List<string> chain, params ILlmClient[] clients) =>
        new(clients, Options.Create(new LlmOptions { Providers = chain }), NullLogger<LlmRouter>.Instance);

    private sealed class FakeLlm(string name, string? reply = null, LlmException? error = null, bool configured = true) : ILlmClient
    {
        public int Calls { get; private set; }
        public string Name => name;
        public bool IsConfigured => configured;

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
        {
            Calls++;
            if (error is not null) throw error;
            return Task.FromResult(new LlmResponse { Message = LlmMessage.Assistant(reply!), Model = $"{name}:fake" });
        }
    }
}
