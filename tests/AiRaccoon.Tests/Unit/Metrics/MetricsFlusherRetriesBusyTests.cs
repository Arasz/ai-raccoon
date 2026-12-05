using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Infrastructure.Metrics;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Metrics;

/// <summary>
///     WP12 Fix C: <c>MetricsFlusher.TrySaveBatchAsync</c> used to drop a batch on the FIRST
///     <c>SqliteException</c>, including a transient BUSY/LOCKED from the same write-lock convoy
///     WP12 fixes elsewhere. It still retries a code-5/6 failure up to 3 attempts with a short
///     bounded backoff before falling back to the existing drop + 970 log — but since ADR-0156 (a)
///     the unit is the store's committed prefix, never the whole batch: a chunk a failed attempt
///     already committed is not offered again.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class MetricsFlusherRetriesBusyTests
{
    private const int Sqlite5Busy = 5;
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 15, 0, 0, 0, TimeSpan.Zero);

    private static Measurement AMeasurement() => new("test.metric", MeasurementKind.Counter, 1, "count", FixedNow);

    [Fact]
    public async Task FlushOnceAsync_StoreThrowsBusyTwiceThenSucceeds_SavesTheBatch()
    {
        var buffer = new MeasurementBuffer(1000);
        buffer.TryEnqueue(AMeasurement());
        var time = new FakeTimeProvider(FixedNow);
        var store = new FlakyMetricsStore(2);
        var flusher = new MetricsFlusher(buffer, store, new InMemorySettings(), time, TestTelemetry.None,
            new FakeLogger<MetricsFlusher>());

        var flushTask = flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        await AdvanceUntilDoneAsync(time, flushTask, TestContext.Current.CancellationToken);

        store.BatchCallCount.ShouldBe(3, "two BUSY failures, then the successful attempt");
        store.SavedBatchSizes.ShouldContain(1, "the batch must have actually landed, not just stopped throwing");
    }

    [Fact]
    public async Task FlushOnceAsync_StoreThrowsBusyThreeTimes_DropsTheBatchAndLogs970Once()
    {
        var buffer = new MeasurementBuffer(1000);
        buffer.TryEnqueue(AMeasurement());
        var time = new FakeTimeProvider(FixedNow);
        var store = new FlakyMetricsStore(3);
        var logger = new FakeLogger<MetricsFlusher>();
        var flusher = new MetricsFlusher(buffer, store, new InMemorySettings(), time, TestTelemetry.None, logger);

        var flushTask = flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        await AdvanceUntilDoneAsync(time, flushTask, TestContext.Current.CancellationToken);

        store.BatchCallCount.ShouldBe(3, "three attempts, all BUSY — never a fourth");
        store.SavedBatchSizes.ShouldBeEmpty("the batch was dropped, not saved");
        logger.Collector.GetSnapshot().Count(r => r.Id.Id == 970).ShouldBe(1, "the drop logs exactly once, not per retry");
    }

    /// <summary>
    ///     ADR-0156 (a): a BUSY raised after some chunks committed retries only the uncommitted
    ///     remainder. Retrying the whole batch would re-insert the committed chunks, and `metrics`
    ///     has no unique key to stop it.
    /// </summary>
    [Fact]
    public async Task FlushOnceAsync_BusyAfterAPartialCommit_RetriesOnlyTheRemainder()
    {
        var buffer = new MeasurementBuffer(1000);
        buffer.TryEnqueue(AMeasurement());
        buffer.TryEnqueue(AMeasurement());
        buffer.TryEnqueue(AMeasurement());
        var time = new FakeTimeProvider(FixedNow);
        var store = new PartialCommitThenBusyStore(committed: 1);
        var flusher = new MetricsFlusher(buffer, store, new InMemorySettings(), time, TestTelemetry.None,
            new FakeLogger<MetricsFlusher>());

        var flushTask = flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        await AdvanceUntilDoneAsync(time, flushTask, TestContext.Current.CancellationToken);

        store.BatchCallCount.ShouldBe(2, "one BUSY attempt, then the remainder");
        store.SavedBatchSizes.ShouldBe([2], "only the two rows the first attempt did not commit are offered again");
    }

    /// <summary>
    ///     ADR-0156 (a)/(d): shutdown can begin inside the retry backoff. The rows the batch still owes
    ///     are abandoned, and the pass that abandons them must count them — an exception thrown from the
    ///     backoff escapes the pass and the count never happens.
    /// </summary>
    [Fact]
    public async Task FlushOnceAsync_HostCancelledInsideTheRetryBackoff_CountsTheRestInsteadOfThrowingPastThePass()
    {
        var buffer = new MeasurementBuffer(1000);
        buffer.TryEnqueue(AMeasurement());
        buffer.TryEnqueue(AMeasurement());
        var time = new FakeTimeProvider(FixedNow);
        var store = new PartialCommitThenBusyStore(committed: 1);
        var flusher = new MetricsFlusher(buffer, store, new InMemorySettings(), time, TestTelemetry.None,
            new FakeLogger<MetricsFlusher>());
        using var host = new CancellationTokenSource();

        var flush = flusher.FlushOnceAsync(host.Token);
        store.BatchCallCount.ShouldBe(1, "the BUSY attempt is parked in the backoff, waiting on the fake clock");

        await host.CancelAsync();

        var thrown = await Record.ExceptionAsync(() => flush);
        thrown.ShouldBeNull(
            "a shutdown inside the backoff abandons rows; it must not throw past the pass that counts them");
        flusher.AbandonedCount.ShouldBe(1, "the one row the batch still owed is counted, not silently dropped");

        buffer.TryEnqueue(AMeasurement());
        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        store.SelfMetrics.Where(m => m.Name == MetricsConfigKeys.AbandonedMetricName).Select(m => m.Value)
            .LastOrDefault()
            .ShouldBe(1d, "and the count reaches metrics.abandoned on the next pass whose save succeeded");
    }

    /// <summary>
    ///     Drives a bounded, short retry backoff on a <see cref="FakeTimeProvider" /> that never
    ///     advances on its own: not a wall-clock wait, a poll bounded by a fake-clock step count
    ///     (mirrors <c>MetricsFlusherTests.AdvanceUntilAsync</c>).
    /// </summary>
    private static async Task AdvanceUntilDoneAsync(FakeTimeProvider time, Task task, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200 && !task.IsCompleted; attempt++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5, cancellationToken);
        }

        await task;
    }

    /// <summary>
    ///     Returns a BUSY failure the given number of times before succeeding, counted only for the
    ///     measurement batch under test — a self-metrics write always succeeds so it never pollutes
    ///     the retry count.
    /// </summary>
    private sealed class FlakyMetricsStore(int failuresBeforeSuccess) : IMetricsStore
    {
        private int _failuresLeft = failuresBeforeSuccess;

        public int BatchCallCount { get; private set; }

        public List<int> SavedBatchSizes { get; } = [];

        public Task<MetricsSaveResult> SaveBatchAsync(IReadOnlyList<Measurement> measurements, CancellationToken cancellationToken = default)
        {
            if (measurements.All(m => m.ProjectId == MetricsConfigKeys.SelfMetricsProjectId))
            {
                return Task.FromResult(new MetricsSaveResult(measurements.Count, measurements.Count, null));
            }

            BatchCallCount++;
            if (_failuresLeft > 0)
            {
                _failuresLeft--;
                return Task.FromResult(new MetricsSaveResult(0, 0, new SqliteException("database is locked", Sqlite5Busy)));
            }

            SavedBatchSizes.Add(measurements.Count);
            return Task.FromResult(new MetricsSaveResult(measurements.Count, measurements.Count, null));
        }
    }

    /// <summary>Commits <paramref name="committed" /> rows then reports BUSY once; every later call succeeds.</summary>
    private sealed class PartialCommitThenBusyStore(int committed) : IMetricsStore
    {
        private bool _failed;

        public int BatchCallCount { get; private set; }

        public List<int> SavedBatchSizes { get; } = [];

        public List<Measurement> SelfMetrics { get; } = [];

        public Task<MetricsSaveResult> SaveBatchAsync(IReadOnlyList<Measurement> measurements, CancellationToken cancellationToken = default)
        {
            if (measurements.All(m => m.ProjectId == MetricsConfigKeys.SelfMetricsProjectId))
            {
                SelfMetrics.AddRange(measurements);
                return Task.FromResult(new MetricsSaveResult(measurements.Count, measurements.Count, null));
            }

            BatchCallCount++;
            if (!_failed)
            {
                _failed = true;
                return Task.FromResult(new MetricsSaveResult(committed, committed, new SqliteException("database is locked", Sqlite5Busy)));
            }

            SavedBatchSizes.Add(measurements.Count);
            return Task.FromResult(new MetricsSaveResult(measurements.Count, measurements.Count, null));
        }
    }
}
