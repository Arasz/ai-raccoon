using System.Globalization;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Infrastructure.Metrics;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Metrics;

/// <summary>
///     SqliteMetricsStore's save path: batch insert, unix-seconds timestamps (matching the bank's
///     convention — SqliteMemoryStore.cs:63,80,496), and the save-time query-identity allowlist
///     (docs/plans/2026-08-15-performance-metrics-implementation.md, WP3 AC6, spec scenario 25).
///     The allowlist is exactly {query_hash, correlation_id}; a measurement whose Tags carry query
///     text is rejected on save, and fails closed on anything it cannot verify as safe.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class SqliteMetricsStoreTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = TestData.CreateTempRoot("airaccoon-metrics-store");
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteMetricsStore _store;

    public SqliteMetricsStoreTests()
    {
        var options = TestData.CreateInfrastructureOptions(_dataRoot);
        _factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
        _store = new SqliteMetricsStore(_factory, NullLogger<SqliteMetricsStore>.Instance);
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    private async Task<int> CountRowsAsync()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        return await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM metrics");
    }

    private async Task<int> CountDistinctValuesAsync()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        return await connection.ExecuteScalarAsync<int>("SELECT COUNT(DISTINCT value) FROM metrics");
    }

    /// <summary>
    ///     Installs a BEFORE INSERT trigger that aborts on one sentinel value, standing in for a
    ///     transient write failure in the middle of a batch. SQLite's RAISE only maps to
    ///     SQLITE_CONSTRAINT, never SQLITE_BUSY, but the property under test is the same one a BUSY
    ///     exercises: the chunk is the retry unit, so an aborted chunk never re-inserts an
    ///     already-committed one.
    /// </summary>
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

    private static readonly string ValidQueryHash = new('a', 64);
    private static readonly string ValidCorrelationId = new('b', 32);

    [RetryFact]
    public async Task SaveBatchAsync_ValidMeasurements_PersistsEveryColumn()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 12.5, "ms", FixedNow,
            ProjectId: "acme", QueryHash: ValidQueryHash, CorrelationId: ValidCorrelationId, Tags: """{"phase":"fts"}""");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        var row = await connection.QuerySingleAsync(
            "SELECT name, kind, value, unit, project_id, query_hash, correlation_id, tags, recorded_at FROM metrics");

        ((string)row.name).ShouldBe("search.fts");
        ((string)row.kind).ShouldBe("Histogram");
        ((double)row.value).ShouldBe(12.5);
        ((string)row.unit).ShouldBe("ms");
        ((string)row.project_id).ShouldBe("acme");
        ((string)row.query_hash).ShouldBe(ValidQueryHash);
        ((string)row.correlation_id).ShouldBe(ValidCorrelationId);
        ((string)row.tags).ShouldBe("""{"phase":"fts"}""");
        ((long)row.recorded_at).ShouldBe(FixedNow.ToUnixTimeSeconds());
    }

    [RetryFact]
    public async Task SaveBatchAsync_EmptyBatch_IsANoOp()
    {
        await _store.SaveBatchAsync([], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0);
    }

    [RetryFact]
    public async Task SaveBatchAsync_MultipleMeasurements_PersistsAll()
    {
        var batch = Enumerable.Range(0, 5)
            .Select(i => new Measurement($"metric.{i}", MeasurementKind.Counter, i, "count", FixedNow))
            .ToList();

        await _store.SaveBatchAsync(batch, TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(5);
    }

    [RetryFact]
    public async Task SaveBatchAsync_MeasurementCarryingQueryTextInTags_IsRejected()
    {
        var carriesQueryText = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            Tags: """{"query":"raw user query text"}""");

        await _store.SaveBatchAsync([carriesQueryText], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "a measurement carrying query text must be rejected on save");
    }

    [RetryTheory]
    [InlineData("""{"queryText":"the raw text"}""")]
    [InlineData("""{"search_query":"the raw text"}""")]
    [InlineData("""{"q":"the raw text"}""")]
    [InlineData("""{"text":"the raw text"}""")]
    public async Task SaveBatchAsync_AnyForbiddenTagKey_IsRejected(string tags)
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow, Tags: tags);

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0);
    }

    [RetryFact]
    public async Task SaveBatchAsync_MalformedTags_FailsClosed()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            Tags: "not valid json");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "tags that cannot be verified safe must be rejected, not admitted");
    }

    [RetryFact]
    public async Task SaveBatchAsync_QueryIdentityIsExactlyHashAndCorrelationId_Allowed()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            QueryHash: ValidQueryHash, CorrelationId: ValidCorrelationId);

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(1, "hash + correlation id are the allowed query-identity fields");
    }

    /// <summary>Denylist-by-key would miss this: "prompt" was never on the old forbidden-key list.</summary>
    [RetryFact]
    public async Task SaveBatchAsync_TagsKeyNotOnTheAllowlist_IsRejected()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            Tags: """{"prompt":"how do I rotate the prod DB password"}""");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "an unlisted Tags key must be rejected, not merely a hand-picked few");
    }

    /// <summary>A key-only check would miss this: the value under an allowed key can still carry raw query text.</summary>
    [RetryFact]
    public async Task SaveBatchAsync_AllowedTagKeyWithAnUnrecognisedValue_IsRejected()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            Tags: """{"phase":"how do I rotate the prod DB password"}""");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "phase's value must be one of the known phase suffixes, not free text");
    }

    /// <summary>
    ///     S1 AC6 (docs/plans/2026-08-17-search-phase-attribution.md): AllowedPhaseValues now derives
    ///     from SearchTimings.SeriesNames, not PhaseNames, so "total" — Total's own suffix, deliberately
    ///     excluded from PhaseNames (F11) — must still survive the allowlist alongside the two new
    ///     phases it was added for.
    /// </summary>
    [RetryTheory]
    [InlineData("open")]
    [InlineData("embed")]
    [InlineData("total")]
    public async Task SaveBatchAsync_PhaseTaggedOpenEmbedOrTotal_Survives(string phase)
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            Tags: $$"""{"phase":"{{phase}}"}""");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(1, $"'{phase}' is a real SearchTimings series suffix and must survive the allowlist");
    }

    [RetryFact]
    public async Task SaveBatchAsync_PhaseTaggedWithAnInventedSuffix_IsRejected()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            Tags: """{"phase":"invented"}""");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "an invented phase suffix must never be admitted, even though it looks like a real one");
    }

    [RetryFact]
    public async Task SaveBatchAsync_QueryHashNotShapedLikeAHash_IsRejected()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            QueryHash: "how do I rotate the prod DB password");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "QueryHash must be a SHA-256 hex digest, not arbitrary text");
    }

    [RetryFact]
    public async Task SaveBatchAsync_CorrelationIdNotShapedLikeAnId_IsRejected()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            CorrelationId: "how do I rotate the prod DB password");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "CorrelationId must be a Guid-v7 N-format id, not arbitrary text");
    }

    [RetryFact]
    public async Task SaveBatchAsync_MixedBatch_RejectsOnlyTheOffendingRow()
    {
        var clean = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow);
        var dirty = new Measurement("search.fts", MeasurementKind.Histogram, 2, "ms", FixedNow,
            Tags: """{"query":"leaked text"}""");

        await _store.SaveBatchAsync([clean, dirty], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(1, "the batch is not all-or-nothing; only the offending row drops");
    }

    /// <summary>
    ///     ADR-0156 (a): 100,000 rows must cost one statement per 500-row chunk, not one per row, and
    ///     must still store every row. Both halves are asserted in one test so an implementation that
    ///     inserts nothing cannot pass the statement count.
    /// </summary>
    [RetryFact]
    public async Task SaveBatchAsync_Of100k_IssuesAtMostOneStatementPerChunk()
    {
        const int rows = 100_000;
        var batch = Enumerable.Range(0, rows)
            .Select(i => new Measurement("bulk.metric", MeasurementKind.Counter, i, "count", FixedNow))
            .ToList();

        await _store.SaveBatchAsync(batch, TestContext.Current.CancellationToken);

        var chunkCount = (rows + SqliteMetricsStore.RowsPerChunk - 1) / SqliteMetricsStore.RowsPerChunk;
        _store.StatementsIssued.ShouldBeLessThanOrEqualTo(chunkCount,
            $"{rows} rows at {SqliteMetricsStore.RowsPerChunk} rows/statement must issue at most {chunkCount} statements");

        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        (await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM metrics")).ShouldBe(rows);
        (await CountDistinctValuesAsync()).ShouldBe(rows,
            "every row must be really stored; a statement count alone would let an insert-nothing implementation pass");
    }

    /// <summary>
    ///     ADR-0156 (a) non-negotiable: one chunk binds RowsPerChunk × ParametersPerRow parameters, and
    ///     that product must fit the pinned build's own SQLITE_MAX_VARIABLE_NUMBER. The limit is read
    ///     from SQLite, never assumed.
    /// </summary>
    [RetryFact]
    public async Task ChunkStatement_BindsFewerParametersThanSqliteAllows()
    {
        SqliteMetricsStore.RowsPerChunk.ShouldBe(500, "ADR-0156 (a) names 500 rows per statement");

        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        var maxVariableNumber = SQLitePCL.raw.sqlite3_limit(connection.Handle!,
            SQLitePCL.raw.SQLITE_LIMIT_VARIABLE_NUMBER, -1);

        maxVariableNumber.ShouldBeGreaterThan(0, "the pinned SQLite build must report its variable limit");
        (SqliteMetricsStore.RowsPerChunk * SqliteMetricsStore.ParametersPerRow)
            .ShouldBeLessThanOrEqualTo(maxVariableNumber,
                $"one chunk binds {SqliteMetricsStore.RowsPerChunk} x {SqliteMetricsStore.ParametersPerRow} parameters");
    }

    /// <summary>
    ///     The defect ADR-0156 (a) removes: a write that fails in a middle chunk leaves the committed
    ///     prefix and never duplicates it on the retry — the retry unit is the failed chunk, not the batch.
    /// </summary>
    [RetryFact]
    public async Task SaveBatchAsync_BusyInChunkN_TimesOutWithNoDuplicateRows()
    {
        const int chunkCount = 5;
        const int rows = chunkCount * SqliteMetricsStore.RowsPerChunk;
        var failingValue = (double)(2 * SqliteMetricsStore.RowsPerChunk);
        await InstallChunkFailureTriggerAsync(failingValue);

        var batch = Enumerable.Range(0, rows)
            .Select(i => new Measurement("chunked.metric", MeasurementKind.Counter, i, "count", FixedNow))
            .ToList();

        var result = await _store.SaveBatchAsync(batch, TestContext.Current.CancellationToken);

        result.Failure.ShouldNotBeNull("a chunk that fails must report the failure, not report success");
        result.Committed.ShouldBe(2 * SqliteMetricsStore.RowsPerChunk,
            "the two chunks before the failing one are committed");
        (await CountRowsAsync()).ShouldBe(result.Committed);
        (await CountDistinctValuesAsync()).ShouldBe(result.Committed,
            "no row may appear twice: the failed chunk must not re-insert a committed chunk");

        await DropChunkFailureTriggerAsync();
        var retry = await _store.SaveBatchAsync(batch.Skip(result.Committed).ToList(),
            TestContext.Current.CancellationToken);

        retry.Failure.ShouldBeNull();
        (await CountRowsAsync()).ShouldBe(rows);
        (await CountDistinctValuesAsync()).ShouldBe(rows,
            "retrying only the uncommitted remainder must not duplicate the committed prefix");
    }

    /// <summary>ADR-0156 (a): a permanent failure after chunk N keeps chunks 0..N-1 and loses nothing else.</summary>
    [RetryFact]
    public async Task SaveBatchAsync_ChunkFailure_KeepsEarlierChunks()
    {
        const int chunkCount = 10;
        const int rows = chunkCount * SqliteMetricsStore.RowsPerChunk;
        var failingValue = (double)(9 * SqliteMetricsStore.RowsPerChunk);
        await InstallChunkFailureTriggerAsync(failingValue);

        var batch = Enumerable.Range(0, rows)
            .Select(i => new Measurement("chunked.metric", MeasurementKind.Counter, i, "count", FixedNow))
            .ToList();

        var result = await _store.SaveBatchAsync(batch, TestContext.Current.CancellationToken);

        result.Failure.ShouldNotBeNull();
        result.Committed.ShouldBe(9 * SqliteMetricsStore.RowsPerChunk);
        _store.StatementsIssued.ShouldBe(10,
            "one statement per attempt: nine committed chunks and the tenth, the one that failed");
        (await CountRowsAsync()).ShouldBe(9 * SqliteMetricsStore.RowsPerChunk);

        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        var lostTail = await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM metrics WHERE value >= @FailingValue", new { FailingValue = failingValue });
        lostTail.ShouldBe(0, "the failing chunk and everything after it are absent, not half-written");
    }

    /// <summary>ADR-0156 (e): trace_id carries its own fail-closed shape gate, exactly like query text.</summary>
    [RetryFact]
    public async Task SaveBatchAsync_MeasurementCarryingQueryTextInTraceId_IsRejected()
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow,
            TraceId: "how do I rotate the prod DB password");

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0, "a trace_id that is not 32 lowercase hex must be rejected like query text");
    }

    [RetryTheory]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdeZ")]
    public async Task SaveBatchAsync_TraceId_WithTheWrongShape_IsRejected(string traceId)
    {
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow, TraceId: traceId);

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        (await CountRowsAsync()).ShouldBe(0);
    }

    /// <summary>ADR-0156 (e): a correctly shaped trace id is stored as its own column, not as a Tags key.</summary>
    [RetryFact]
    public async Task SaveBatchAsync_WithARealTraceId_IsStored()
    {
        const string traceId = "0123456789abcdef0123456789abcdef";
        var measurement = new Measurement("search.fts", MeasurementKind.Histogram, 1, "ms", FixedNow, TraceId: traceId);

        await _store.SaveBatchAsync([measurement], TestContext.Current.CancellationToken);

        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        (await connection.ExecuteScalarAsync<string>("SELECT trace_id FROM metrics")).ShouldBe(traceId);
        (await connection.ExecuteScalarAsync<string>("SELECT tags FROM metrics")).ShouldBeNull(
            "trace_id is a column, never a Tags key");
    }
}
