using Microsoft.Extensions.Hosting;

namespace Nachos.Evals.Tests;

/// <summary>
/// A service that fails only once it is asked to stop, so a test of that failure never races the host's shutdown. Its work
/// waits for its stopping token, then faults if <paramref name="workFaults"/> and otherwise ends cancelled, as a stopped
/// work does; its stop, once the base stop has waited for the work, throws if <paramref name="stopFails"/>. Both throw a
/// <see cref="ShutdownFaultException"/>, which <see cref="Program"/> does not map to a failed run by itself.
/// </summary>
internal sealed class ShutdownFaultingService(bool workFaults, bool stopFails) : BackgroundService
{
    public const string WorkFault = "the work failed once it was asked to stop";
    public const string StopFault = "the stop failed";

    private readonly TaskCompletionSource _workBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _disposed;

    public bool Disposed => _disposed;

    /// <summary>
    /// Returns once the work has begun. On .NET 10 a <see cref="BackgroundService"/> stopped before its work was scheduled
    /// cancels it unrun, so it would never fault.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        await _workBegan.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (stopFails)
        {
            throw new ShutdownFaultException(StopFault);
        }
    }

    public override void Dispose()
    {
        _disposed = true;
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _workBegan.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (workFaults)
        {
            throw new ShutdownFaultException(WorkFault);
        }

        stoppingToken.ThrowIfCancellationRequested();
    }
}

/// <summary>A failure of no type <see cref="Program"/> maps to a failed run.</summary>
internal sealed class ShutdownFaultException(string message) : Exception(message);
