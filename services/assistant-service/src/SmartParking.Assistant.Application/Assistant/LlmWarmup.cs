using System.Diagnostics;

namespace SmartParking.Assistant.Application.Assistant;

/// <summary>Model warm-up progress (singleton) – the /demo page shows it so testers know why the first reply is slow.</summary>
public sealed class LlmWarmupStatus
{
    private volatile string _state = "idle";

    /// <summary>"idle" | "running" | "done" | "failed".</summary>
    public string State => _state;
    public int Completed { get; private set; }
    public int Total { get; private set; }

    internal void Start(int total) { (Total, Completed) = (total, 0); _state = "running"; }
    internal void Step() => Completed++;
    internal void Finish(bool ok) => _state = ok ? "done" : "failed";
}

/// <summary>
/// Sends a short greeting through the exact request <see cref="AssistantOrchestrator"/> builds (signed-in user, text then voice channel)
/// so the self-hosted model pre-processes the fixed part of the prompt. Stores no conversation, calls no tool.
/// </summary>
public sealed class LlmWarmup(LlmRouter llm, ToolRegistry tools, LlmWarmupStatus status, ILogger<LlmWarmup> logger)
{
    private static readonly AssistantChannel[] Channels = [AssistantChannel.Text, AssistantChannel.Voice];

    public async Task RunAsync(CancellationToken ct)
    {
        status.Start(Channels.Length);
        var ok = true;
        foreach (var channel in Channels)
        {
            var context = new ToolContext
            {
                ConversationId = "warmup",
                UserId = "warmup",            // signed-in tool set (the /demo page selects a sample user by default)
                Channel = channel,
                Now = VietnamTime.Now,
                PendingActionTtl = TimeSpan.FromMinutes(15)
            };
            var request = AssistantOrchestrator.BuildRequest(context, [LlmMessage.User("xin chào")], tools);
            ok &= await WarmChannelAsync(channel, request, ct);
            status.Step();
        }
        status.Finish(ok);
    }

    // Retry once: on CPU, a tester's chat arriving mid warm-up pushes both past the timeout;
    // the prompt the model already processed stays cached, so the second attempt is usually quick.
    private async Task<bool> WarmChannelAsync(AssistantChannel channel, LlmRequest request, CancellationToken ct)
    {
        const int attempts = 2;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await llm.GenerateAsync(request, providerOverride: null, ct);
                logger.LogInformation("LLM warm-up {Channel} channel: {Seconds:F0}s (attempt {Attempt})", channel, stopwatch.Elapsed.TotalSeconds, attempt);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("LLM warm-up {Channel} channel failed on attempt {Attempt}/{Attempts} after {Seconds:F0}s: {Error}",
                    channel, attempt, attempts, stopwatch.Elapsed.TotalSeconds, ex.Message);
            }
        }
        return false;
    }
}
