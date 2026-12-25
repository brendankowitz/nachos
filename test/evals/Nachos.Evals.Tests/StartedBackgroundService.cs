using Microsoft.Extensions.Hosting;

namespace Nachos.Evals.Tests;

/// <summary>A test double whose startup waits for the work delegate to enter or be cancelled before entry.</summary>
internal abstract class StartedBackgroundService : BackgroundService
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Started => _started.Task;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        // An empty backlog lets EvalHost stop immediately. Wait until the queued delegate is running so
        // the stop exercises RunAsync instead of cancelling it before it starts. If the caller
        // cancels first, let the host record the service and inspect ExecuteTask during teardown.
        await Task.WhenAny(Started, ExecuteTask!).ConfigureAwait(false);
    }

    protected sealed override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _started.TrySetResult();
        return RunAsync(stoppingToken);
    }

    protected abstract Task RunAsync(CancellationToken stoppingToken);
}
