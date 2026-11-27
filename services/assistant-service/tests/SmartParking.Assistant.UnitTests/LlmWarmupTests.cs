using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Abstractions;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Application.Llm;
using SmartParking.Assistant.Application.Tools;
using SmartParking.Assistant.Application.Tools.Account;
using SmartParking.Assistant.Infrastructure.Backend.Mock;
using SmartParking.Assistant.Infrastructure.Configuration;

namespace SmartParking.Assistant.UnitTests;

public class LlmWarmupTests
{
    private sealed class FakeLlm(Func<LlmRequest, int, LlmResponse> reply) : ILlmClient
    {
        public List<LlmRequest> Requests { get; } = [];
        public string Name => "Local";
        public bool IsConfigured => true;

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(reply(request, Requests.Count));
        }
    }

    private static LlmResponse Ok() => new() { Message = LlmMessage.Assistant("chào"), Model = "local:m" };

    private static (LlmWarmup Warmup, LlmWarmupStatus Status) Create(ILlmClient llm)
    {
        var backend = new MockParkingBackendClient(Options.Create(new MockDataOptions { Seed = 42 }), NullLogger<MockParkingBackendClient>.Instance);
        var registry = new ToolRegistry([new GetMyVehiclesTool(backend)], NullLogger<ToolRegistry>.Instance);
        var router = new LlmRouter([llm], Options.Create(new LlmOptions { Providers = ["Local"] }), NullLogger<LlmRouter>.Instance);
        var status = new LlmWarmupStatus();
        return (new LlmWarmup(router, registry, status, NullLogger<LlmWarmup>.Instance), status);
    }

    [Fact]
    public void Initial_status_is_idle_with_zero_counts()
    {
        var status = new LlmWarmupStatus();

        Assert.Equal("idle", status.State);
        Assert.Equal(0, status.Completed);
        Assert.Equal(0, status.Total);
    }

    [Fact]
    public async Task Warms_text_and_voice_channels_with_signed_in_tools_and_marks_done()
    {
        var llm = new FakeLlm((_, _) => Ok());
        var (warmup, status) = Create(llm);

        await warmup.RunAsync(CancellationToken.None);

        Assert.Equal("done", status.State);
        Assert.Equal(2, status.Completed);
        Assert.Equal(2, status.Total);
        Assert.Equal(2, llm.Requests.Count);
        Assert.All(llm.Requests, r =>
        {
            Assert.Equal("xin chào", Assert.Single(r.Messages).Text);
            Assert.Contains(r.Tools, t => t.Name == "get_my_vehicles");
        });
        Assert.NotEqual(llm.Requests[0].SystemPrompt, llm.Requests[1].SystemPrompt);
    }

    [Fact]
    public async Task Retries_once_per_channel_on_transient_error_and_succeeds()
    {
        var llm = new FakeLlm((_, attempt) => attempt == 1
            ? throw new LlmException(LlmErrorKind.Timeout, "timeout")
            : Ok());
        var (warmup, status) = Create(llm);

        await warmup.RunAsync(CancellationToken.None);

        Assert.Equal("done", status.State);
        Assert.Equal(2, status.Completed);
        Assert.Equal(3, llm.Requests.Count);
    }

    [Fact]
    public async Task Retries_when_non_caller_task_canceled_exception_is_thrown()
    {
        var llm = new FakeLlm((_, attempt) => attempt == 1
            ? throw new TaskCanceledException("http timeout")
            : Ok());
        var (warmup, status) = Create(llm);

        await warmup.RunAsync(CancellationToken.None);

        Assert.Equal("done", status.State);
        Assert.Equal(3, llm.Requests.Count);
    }

    [Fact]
    public async Task Marks_failed_when_one_channel_fails_both_attempts_and_still_warms_other()
    {
        var llm = new FakeLlm((_, call) => call <= 2
            ? throw new LlmException(LlmErrorKind.Unavailable, "down")
            : Ok());
        var (warmup, status) = Create(llm);

        await warmup.RunAsync(CancellationToken.None);

        Assert.Equal("failed", status.State);
        Assert.Equal(2, status.Completed);
        Assert.Equal(2, status.Total);
        Assert.Equal(3, llm.Requests.Count);
    }

    [Fact]
    public async Task Marks_failed_after_four_calls_when_both_channels_fail()
    {
        var llm = new FakeLlm((_, _) => throw new LlmException(LlmErrorKind.Unavailable, "down"));
        var (warmup, status) = Create(llm);

        await warmup.RunAsync(CancellationToken.None);

        Assert.Equal("failed", status.State);
        Assert.Equal(2, status.Completed);
        Assert.Equal(4, llm.Requests.Count);
    }

    [Fact]
    public async Task Propagates_caller_cancellation_without_retrying()
    {
        using var cts = new CancellationTokenSource();
        var llm = new FakeLlm((_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var (warmup, _) = Create(llm);

        await Assert.ThrowsAsync<OperationCanceledException>(() => warmup.RunAsync(cts.Token));
        Assert.Single(llm.Requests);
    }
}
