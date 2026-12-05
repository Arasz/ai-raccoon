using System.Globalization;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Infrastructure.Metrics;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Tests.TestHelpers;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Metrics;

/// <summary>
///     ADR-0156 (a) against a real bank: the retry after a BUSY must resume where the store stopped,
///     and the store stops after the last row it committed — not after the last row it *allowed*.
///     The two differ by the rows the save-time allowlist rejected, so a retry offset of
///     <c>Committed</c> restarts inside the rejected run and re-inserts rows that already committed.
///     <c>metrics</c> has no unique key, so those duplicates persist and inflate every aggregate.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class MetricsFlusherChunkRetryOffsetTests : IDisposable
{
    /// <summary>Rejected rows first, then this many allowed rows: two chunks, with the rejects before the first boundary.</summary>
    private const int Allowed = 600;

    /// <summary>The allowed row the injected chunk failure aborts on — the first row of chunk 2.</summary>
    private const double FailingValue = SqliteMetricsStore.RowsPerChunk;

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = TestData.CreateTempRoot("airaccoon-metrics-retry-offset");
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteMetricsStore _inner;

    public MetricsFlusherChunkRetryOffsetTests()
    {
        var options = TestData.CreateInfrastructureOptions(_dataRoot);
        _factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
        _inner = new SqliteMetricsStore(_factory, new FakeLogger<SqliteMetricsStore>());
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    /// <summary>
    ///     A rejection before the first chunk boundary is what makes the offset and the count disagree:
    ///     the store commits 500 allowed rows at offered indices 3-502, so the retry must start at 503.
    ///     Starting at 500 offers the run 497-499 again, and those three rows land twice.
    /// </summary>
    [RetryFact]
    public async Task FlushOnceAsync_BusyAfterAChunkWithRejectionsBeforeTheBoundary_RetriesAtTheLastCommittedRow()
    {
        const int rejected = 3;
        await InstallChunkFailureTriggerAsync(FailingValue);

        var buffer = new MeasurementBuffer(Allowed + rejected + 16);
        for (var i = 0; i < rejected; i++)
        {
            buffer.TryEnqueue(CarriesQueryText()).ShouldBeTrue();
        }

        for (var i = 0; i < Allowed; i++)
        {
            buffer.TryEnqueue(AnAllowedRow(i)).ShouldBeTrue();
        }

        var time = new FakeTimeProvider(FixedNow);
        var store = new BusyAfterTheFirstPartialCommitStore(_inner, DropChunkFailureTriggerAsync);
        var flusher = new MetricsFlusher(buffer, store, new InMemorySettings(), time, TestTelemetry.None,
            new FakeLogger<MetricsFlusher>());

        var flush = flusher.FlushOnceAsync(TestContext.Current.CancellationToken);
        await AdvanceUntilDoneAsync(time, flush);
        await flush;

        store.AllowedResults.ShouldNotBeEmpty("the allowed batch reached the store at least once");
        var first = store.AllowedResults[0];
        first.Committed.ShouldBe(SqliteMetricsStore.RowsPerChunk, "chunk 1 committed");
        first.Consumed.ShouldBe(SqliteMetricsStore.RowsPerChunk + rejected,
            "the store consumed the three rejected rows too — the retry offset is 503, not 500");

        store.OfferedBatchSizes.ShouldBe([Allowed + rejected, Allowed - SqliteMetricsStore.RowsPerChunk],
            "the retry offers the 100 rows the first attempt did not finish with, and none of the 500 it committed");

        (await CountRowsAsync()).ShouldBe(Allowed,
            "the bank holds exactly the deduplicated rows that were seeded — no duplicate from the retry");
        (await CountDistinctValuesAsync()).ShouldBe(Allowed, "no value may appear twice");
    }

    private static Measurement AnAllowedRow(int value) =>
        new("retry.offset", MeasurementKind.Counter, value, "count", FixedNow);

    /// <summary>A measurement the save-time allowlist rejects: a Tags key that is not on the list.</summary>
    private static Measurement CarriesQueryText() =>
        new("retry.offset", MeasurementKind.Counter, -1, "count", FixedNow,
            Tags: """{"query":"raw user query text"}""");

    private async Task InstallChunkFailureTriggerAsync(double failingValue)
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(
            $"""
             CREATE TRIGGER metrics_chunk_failure BEFORE INSERT ON metrics
             WHEN NEW.value = {failingValue.ToString(CultureInfo.InvariantCulture)}
             BEGIN SELECT RAISE(ABORT, 'injected chunk failure'); END;
             """);
    }

    private async Task DropChunkFailureTriggerAsync()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        await connection.ExecuteAsync("DROP TRIGGER metrics_chunk_failure");
    }

    private async Task<int> CountRowsAsync()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        return await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM metrics WHERE name = 'retry.offset'");
    }

    private async Task<int> CountDistinctValuesAsync()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        return await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(DISTINCT value) FROM metrics WHERE name = 'retry.offset'");
    }

    /// <summary>
    ///     Advances the fake clock until the flusher has made its retry attempt. The retry backoff is on
    ///     the injected <see cref="TimeProvider" />, so it never passes on its own; the poll is bounded by
    ///     a step count, not a wall-clock wait (ADR-0062).
    /// </summary>
    private static async Task AdvanceUntilDoneAsync(FakeTimeProvider time, Task flush)
    {
        for (var attempt = 0; attempt < 200 && !flush.IsCompleted; attempt++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    ///     The real store's chunking and allowlist, with the injected chunk abort re-labelled as the
    ///     BUSY the flusher's retry branch is keyed on. SQLite's <c>RAISE</c> cannot produce a BUSY, so
    ///     the trigger supplies the partial commit and this wrapper supplies the code the retry reads.
    ///     The trigger is dropped before the failure is returned, so the retry can land.
    /// </summary>
    private sealed class BusyAfterTheFirstPartialCommitStore(IMetricsStore inner, Func<Task> clearFault) : IMetricsStore
    {
        private bool _relabelled;

        public List<MetricsSaveResult> AllowedResults { get; } = [];

        public List<int> OfferedBatchSizes { get; } = [];

        public async Task<MetricsSaveResult> SaveBatchAsync(IReadOnlyList<Measurement> measurements,
            CancellationToken cancellationToken = default)
        {
            if (measurements.All(m => m.ProjectId == MetricsConfigKeys.SelfMetricsProjectId))
            {
                return await inner.SaveBatchAsync(measurements, cancellationToken);
            }

            OfferedBatchSizes.Add(measurements.Count);
            var result = await inner.SaveBatchAsync(measurements, cancellationToken);
            AllowedResults.Add(result);
            if (result.Failure is null || _relabelled)
            {
                return result;
            }

            _relabelled = true;
            await clearFault();
            return result with { Failure = new SqliteException("database is locked", 5) };
        }
    }
}
