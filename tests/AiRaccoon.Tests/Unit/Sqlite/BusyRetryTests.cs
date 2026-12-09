using AiRaccoon.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Sqlite;

/// <summary>
///     ADR-0168: only SQLITE_BUSY/LOCKED is retried, the delay runs on the injected clock so the
///     pass deadline bounds it, and the attempt count is the ceiling rather than the loop condition.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class BusyRetryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task RunAsync_ABusyAttempt_IsRetriedAfterTheDelay()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Now);
        var retry = new BusyRetry(2, Delay, time);
        var calls = 0;

        var run = retry.RunAsync(() => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<int>(new SqliteException("database is locked", 5))
            : Task.FromResult(42), ct);

        run.IsCompleted.ShouldBeFalse("the retry waits on the injected clock, so nothing moves without an advance");

        time.Advance(Delay - TimeSpan.FromMilliseconds(1));
        run.IsCompleted.ShouldBeFalse("one millisecond short of the delay is still waiting");

        time.Advance(TimeSpan.FromMilliseconds(1));
        (await run.WaitAsync(TimeSpan.FromSeconds(10), ct)).ShouldBe(42);
        calls.ShouldBe(2, "the busy attempt is retried exactly once");
    }

    [Fact]
    public async Task RunAsync_EveryAttemptBusy_RethrowsAfterTheAttemptCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Now);
        var retry = new BusyRetry(3, Delay, time);
        var calls = 0;

        var run = retry.RunAsync(() =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<int>(new SqliteException("database is locked", 5));
        }, ct);

        for (var i = 0; i < 100 && !run.IsCompleted; i++)
        {
            time.Advance(Delay);
            await Task.Delay(5, ct);
        }

        await Should.ThrowAsync<SqliteException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        calls.ShouldBe(3, "three attempts and no fourth: the attempt count is the ceiling");
    }

    [Fact]
    public async Task RunAsync_Cancellation_IsNeverRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Now);
        var retry = new BusyRetry(3, Delay, time);
        var calls = 0;

        var run = retry.RunAsync<int>(() =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<int>(new OperationCanceledException());
        }, ct);

        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        calls.ShouldBe(1, "cancellation is the pass ending, not a lock");
    }

    [Fact]
    public async Task RunAsync_ANonBusyFault_IsNotRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(Now);
        var retry = new BusyRetry(3, Delay, time);
        var calls = 0;

        var run = retry.RunAsync<int>(() =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<int>(new InvalidOperationException("not a lock"));
        }, ct);

        await Should.ThrowAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), ct));
        calls.ShouldBe(1, "only the bank's busy codes are transient; anything else is a real fault");
    }
}
