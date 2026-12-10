using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Observability;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Shouldly;
using Xunit;
using xRetry.v3;
using LogEntry = AiRaccoon.Core.Observability.LogEntry;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     ADR-0168 decision 1 against the real wiring: one attempt already waits the bank's 5 s busy
///     timeout, so a lock held past it costs a retry instead of the drained batch.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class SqliteLogStoreBusyRetryTests : IDisposable
{
    private const int Rows = 500;

    /// <summary>Comfortably past the 5 s busy timeout, so the first attempt has already lost.</summary>
    private static readonly TimeSpan LockHeld = TimeSpan.FromSeconds(5.5);

    private readonly string _dataRoot = TestData.CreateTempRoot("log-store-busy-retry");
    private readonly SqliteConnectionFactory _factory;

    public SqliteLogStoreBusyRetryTests()
    {
        var options = TestData.CreateInfrastructureOptions(_dataRoot);
        _factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    /// <summary>
    ///     Two chunks, and the lock crosses the boundary between them: the retried unit must be the
    ///     chunk that lost, never the batch, so no committed row is written twice.
    /// </summary>
    [RetryFact]
    public async Task SaveBatchAsync_TwoChunks_RetryingDoesNotWriteACommittedChunkAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        const int twoChunks = SqliteLogStore.RowsPerChunk + 100;

        var store = new SqliteLogStore(_factory, new AssemblyBuildStamp(typeof(SqliteLogStore).Assembly),
            new SecretValuesReader(), new LogRetentionService(TimeProvider.System), TimeProvider.System);
        var snapshotId = await store.GetOrCreateSnapshotAsync(ct);
        var entries = Enumerable.Range(0, twoChunks)
            .Select(i => new LogEntry(DateTimeOffset.UnixEpoch, "Error", 901, "Test.Category", $"row {i}",
                SnapshotId: snapshotId))
            .ToList();

        // Hold the lock long enough to swallow chunk one's first attempt only.
        await using var holder = await _factory.OpenBankAsync(ct);
        await holder.ExecuteAsync(new CommandDefinition("BEGIN IMMEDIATE", cancellationToken: ct));
        var release = Task.Run(async () =>
        {
            await Task.Delay(LockHeld, ct);
            await holder.ExecuteAsync(new CommandDefinition("ROLLBACK", cancellationToken: ct));
        }, ct);
        var save = Task.Run(() => store.SaveBatchAsync(entries, ct), ct);

        await release;
        var result = await save.WaitAsync(TimeSpan.FromSeconds(60), ct);

        result.Failure.ShouldBeNull();
        result.Committed.ShouldBe(twoChunks);
        await using var verify = await _factory.OpenBankAsync(ct);
        var stored = await verify.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT COUNT(*) FROM log_entries", cancellationToken: ct));
        stored.ShouldBe(twoChunks, "a retried chunk must not duplicate an already committed one");
    }

    [RetryFact]
    public async Task SaveBatchAsync_AWriterHoldsTheLockPastTheBusyTimeout_RetriesAndCommitsTheWholeBatch()
    {
        var ct = TestContext.Current.CancellationToken;

        // The system clock, not a fake one: the retry's 200 ms delay must elapse for real.
        var store = new SqliteLogStore(_factory, new AssemblyBuildStamp(typeof(SqliteLogStore).Assembly),
            new SecretValuesReader(), new LogRetentionService(TimeProvider.System), TimeProvider.System);
        var snapshotId = await store.GetOrCreateSnapshotAsync(ct);
        var entries = Enumerable.Range(0, Rows)
            .Select(i => new LogEntry(DateTimeOffset.UnixEpoch, "Error", 900, "Test.Category", $"row {i}",
                SnapshotId: snapshotId))
            .ToList();

        await using var holder = await _factory.OpenBankAsync(ct);
        await holder.ExecuteAsync(new CommandDefinition("BEGIN IMMEDIATE", cancellationToken: ct));

        // Both sides run off the test thread: a first attempt blocks its caller inside the busy wait,
        // so waiting for it inline would leave the release timer unarmed until the attempt had lost.
        var release = Task.Run(async () =>
        {
            await Task.Delay(LockHeld, ct);
            await holder.ExecuteAsync(new CommandDefinition("ROLLBACK", cancellationToken: ct));
        }, ct);
        var save = Task.Run(() => store.SaveBatchAsync(entries, ct), ct);

        await release;
        var result = await save.WaitAsync(TimeSpan.FromSeconds(30), ct);

        result.Failure.ShouldBeNull("the first attempt cannot outlive the busy timeout, so a second one won the lock");
        result.Committed.ShouldBe(Rows, "one chunk, one attempt that lost and one that committed");

        await using var verify = await _factory.OpenBankAsync(ct);
        var stored = await verify.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT COUNT(*) FROM log_entries", cancellationToken: ct));
        stored.ShouldBe(Rows, "every drained row reached the bank, so nothing was dropped");
    }
}
