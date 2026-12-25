using Microsoft.Extensions.Hosting;

namespace Nachos.Evals.Tests;

internal abstract class StartedBackgroundService : BackgroundService
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Started => _started.Task;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        // An empty backlog lets EvalHost stop immediately. Wait until the queued delegate is running so
        // the stop exercises the work below instead of cancelling it before it starts.
        await Started.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    protected sealed override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _started.SetResult();
        return RunAsync(stoppingToken);
    }

    protected abstract Task RunAsync(CancellationToken stoppingToken);
}
