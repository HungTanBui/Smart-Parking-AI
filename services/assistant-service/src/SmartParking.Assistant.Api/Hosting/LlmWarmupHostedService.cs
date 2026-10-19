using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Api.Hosting;

/// <summary>Enabled by Assistant:WarmUpOnStartup (off by default; on in Demo). Runs in the background once the app accepts requests.</summary>
public sealed class LlmWarmupHostedService(
    IServiceScopeFactory scopes,
    IOptions<AssistantOptions> options,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WarmUpOnStartup) return;

        // Wait for startup to finish so warm-up doesn't slow it down.
        var started = new TaskCompletionSource();
        await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            await started.Task.WaitAsync(stoppingToken);

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LlmWarmup>().RunAsync(stoppingToken);
    }
}
