namespace Nachos.DataLayer.SqlServer.Storage;

/// <summary>
/// The bounded retry of a dream producer (D26): the attempt runs in a fresh transaction each time and is retried only when
/// it was chosen as a deadlock victim (a raw SQL 1205) or its application lock failed with contention
/// (<see cref="DreamEnqueueContentionException"/>). There are exactly <see cref="MaxAttempts"/> attempts in total; the last
/// failure is rethrown. Any other exception, cancellation included, passes through after one attempt.
/// </summary>
internal static class DeadlockRetry
{
    public const int MaxAttempts = 3;

    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        for (var attempts = 1; ; attempts++)
        {
            try
            {
                return await attempt(ct);
            }
            catch (Exception exception) when (attempts < MaxAttempts && IsRetryable(exception))
            {
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private static bool IsRetryable(Exception exception) =>
        exception is DreamEnqueueContentionException || SqlErrors.IsDeadlockVictim(exception);
}
