using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Maintenance;

/// <summary>
///     ADR-0156 (f) has a race the transaction alone cannot close: the pass reads <c>overflow</c>
///     inside a deferred transaction, so a second pruner that commits in that window makes this one's
///     snapshot stale and SQLite answers SQLITE_BUSY_SNAPSHOT on the first write. Both pruners are
///     doing the bank's own bounded work, so losing the race is a retry, not a failed pass.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogRetentionBusyRetryTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = TestData.CreateTempRoot("log-retention-busy");
    private readonly SqliteConnectionFactory _factory;

    public LogRetentionBusyRetryTests()
    {
        var options = TestData.CreateInfrastructureOptions(_dataRoot);
        _factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
    }

    public void Dispose()
    {
        LogRetentionService.TestOnlyBetweenRollupAndDeleteAsync.Value = null;
        TestData.DeleteTempRoot(_dataRoot);
    }

    /// <summary>
    ///     The loser of the race rolls back and re-reads. The roll-back is what makes the retry safe:
    ///     the first attempt's roll-up never committed, so the second counts the same rows once.
    /// </summary>
    [RetryFact]
    public async Task PruneAsync_BusyOnTheFirstAttempt_RetriesOnceAndConvergesToOneRollUp()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        for (var i = 0; i < 4; i++)
        {
            await SeedAsync(connection, Now.AddDays(-20).AddMinutes(i));
        }

        var attempts = 0;
        LogRetentionService.TestOnlyBetweenRollupAndDeleteAsync.Value = (_, _, _) =>
        {
            attempts++;
            return attempts == 1
                ? throw new SqliteException("database is locked", 5)
                : Task.CompletedTask;
        };

        var report = await PruneAsync(connection);

        attempts.ShouldBe(2, "the lost write-lock race is retried once, not surfaced to the job");
        report.LiveRowsDeleted.ShouldBe(4);
        (await LiveCountAsync(connection)).ShouldBe(0);
        (await AggregateSumAsync(connection)).ShouldBe(4,
            "the first attempt rolled back its roll-up, so the retry counts the four rows exactly once");
    }

    /// <summary>The positive control: a failure that is not the race must not be retried — it is a real defect.</summary>
    [RetryFact]
    public async Task PruneAsync_FailsForAnyOtherReason_SurfacesItOnTheFirstAttempt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        await SeedAsync(connection, Now.AddDays(-20));

        var attempts = 0;
        LogRetentionService.TestOnlyBetweenRollupAndDeleteAsync.Value = (_, _, _) =>
        {
            attempts++;
            throw new InvalidOperationException("not a lock race");
        };

        await Should.ThrowAsync<InvalidOperationException>(() => PruneAsync(connection));

        attempts.ShouldBe(1, "only SQLITE_BUSY/LOCKED is the race; anything else is reported at once");
    }

    private Task<LogRetentionReport> PruneAsync(SqliteConnection connection) =>
        new LogRetentionService(new FakeTimeProvider(Now)).PruneAsync(connection, TestContext.Current.CancellationToken);

    private async Task<SqliteConnection> OpenAsync() => await _factory.OpenBankAsync(TestContext.Current.CancellationToken);

    private static Task<int> SeedAsync(SqliteConnection connection, DateTimeOffset recordedAt) =>
        connection.ExecuteAsync(
            "INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, app_version) VALUES (@recordedAt, 'Warning', 980, 'Test.Category', 'the message', NULL, '9.9.9')",
            new { recordedAt = recordedAt.ToUnixTimeSeconds() });

    private static Task<long> LiveCountAsync(SqliteConnection connection) =>
        connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM log_entries");

    private static Task<long> AggregateSumAsync(SqliteConnection connection) =>
        connection.ExecuteScalarAsync<long>("SELECT COALESCE(SUM(count), 0) FROM log_aggregates");
}
