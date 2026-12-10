using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Sqlite;

/// <summary>
///     Runs one bank write again when it loses the write lock: at most <c>attempts</c> attempts,
///     <c>delay</c> apart on the injected clock, retrying only <see cref="SqliteException" /> codes 5 and 6.
/// </summary>
/// <remarks>
///     The attempt count is the ceiling, not the bound: one attempt already waits the bank's busy
///     timeout, so the caller's own deadline is what stops a second full wait.
/// </remarks>
internal sealed class BusyRetry(int attempts, TimeSpan delay, TimeProvider timeProvider)
{
    /// <summary>
    ///     The operation's value, or its last exception rethrown once the attempts are exhausted.
    ///     Cancellation is never retried — it is the caller's deadline ending the work, not a lock.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (attempt < attempts && ex is not OperationCanceledException && ex.IsBankBusy())
            {
                // A zero delay is a real case: the attempt that lost the lock already spent the bank's
                // busy timeout, so the spacing is inherent and a second wait would only lengthen it.
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, timeProvider, cancellationToken);
                }
            }
        }
    }
}
