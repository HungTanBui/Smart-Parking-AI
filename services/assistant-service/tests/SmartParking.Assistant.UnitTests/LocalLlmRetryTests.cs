using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Infrastructure.Configuration;
using SmartParking.Assistant.Infrastructure.Llm;

namespace SmartParking.Assistant.UnitTests;

/// <summary>v6 1000-case eval: Ollama cuts off a reply that repeats tokens ("token repeat limit reached", HTTP 500) → retry once.</summary>
public class LocalLlmRetryTests
{
    private const string RepeatLimit = """{"error":"prediction aborted, token repeat limit reached"}""";
    private const string Ok = """{"model":"m","choices":[{"message":{"role":"assistant","content":"xin chào"},"finish_reason":"stop"}]}""";

    [Fact]
    public async Task Retries_once_when_the_model_hits_the_repeat_limit()
    {
        var handler = new Scripted((HttpStatusCode.InternalServerError, RepeatLimit), (HttpStatusCode.OK, Ok));

        var response = await Client(handler).GenerateAsync(Request(), CancellationToken.None);

        Assert.Equal("xin chào", response.Text);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Gives_up_after_the_retry_and_on_other_server_errors()
    {
        var repeated = new Scripted((HttpStatusCode.InternalServerError, RepeatLimit), (HttpStatusCode.InternalServerError, RepeatLimit));
        await Assert.ThrowsAsync<LlmException>(() => Client(repeated).GenerateAsync(Request(), CancellationToken.None));
        Assert.Equal(2, repeated.Calls);

        var crash = new Scripted((HttpStatusCode.InternalServerError, """{"error":"model runner crashed"}"""));
        await Assert.ThrowsAsync<LlmException>(() => Client(crash).GenerateAsync(Request(), CancellationToken.None));
        Assert.Equal(1, crash.Calls);
    }

    [Fact]
    public async Task The_cloud_workers_starting_message_is_not_taken_as_a_model_reply()
    {
        // Arrange: what deploy/llm-cloud/worker answers while the GPU boots
        const string wake = """{"id":"chatcmpl-wake-1792654000000","object":"chat.completion","model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"Trợ lý AI đang khởi động, bạn vui lòng thử lại sau ít phút nhé."},"finish_reason":"stop"}]}""";

        // Act
        var ex = await Assert.ThrowsAsync<LlmException>(() => Client(new Scripted((HttpStatusCode.OK, wake))).GenerateAsync(Request(), CancellationToken.None));

        // Assert
        Assert.Equal(LlmErrorKind.Starting, ex.Kind);
    }

    private static OpenAiCompatibleLlmClient Client(HttpMessageHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("http://llm.test/v1/") },
        Options.Create(new LocalLlmOptions { BaseUrl = "http://llm.test/v1/", Model = "m" }),
        NullLogger<OpenAiCompatibleLlmClient>.Instance);

    private static LlmRequest Request() => new("system", [LlmMessage.User("chào")], [], null);

    private sealed class Scripted(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = replies[Calls++];
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
