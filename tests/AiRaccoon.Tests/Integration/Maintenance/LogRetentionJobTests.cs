using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Maintenance;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Maintenance;

/// <summary>
///     The log sink's reaper (ADR-0156 (f)). The transaction makes "a crash leaves both untouched"
///     true for any statement order, so these tests assert the order as well: at the between-point
///     the aggregate already holds the roll-up and the live rows are still there. A reaper is only
///     tested once it has run against a non-empty table — <c>app_version</c> is NOT NULL in
///     <c>log_aggregates</c>, so a roll-up SELECT that omits it throws on the first real pass.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogRetentionJobTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = TestData.CreateTempRoot("log-retention-job");
    private readonly SqliteConnectionFactory _factory;
    private readonly FakeTimeProvider _time = new(Now);

    public LogRetentionJobTests()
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
    ///     The roll-up is idempotent only because the DELETE follows it in the same transaction: a
    ///     second pass must find nothing dead, not count the same rows again. And because one
    ///     transaction makes any statement ORDER survive a rollback, the between-point asserts order
    ///     too — the aggregate already carries the roll-up while every live row is still present.
    /// </summary>
    [RetryFact]
    public async Task RunAsync_Twice_DoesNotDoubleCountTheAggregate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        for (var i = 0; i < 4; i++)
        {
            await SeedAsync(connection, Now.AddDays(-20).AddMinutes(i));
        }

        var atHook = new List<(long Aggregate, long Live)>();
        LogRetentionService.TestOnlyBetweenRollupAndDeleteAsync.Value = async (hookConnection, transaction, token) =>
            atHook.Add((
                await hookConnection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COALESCE(SUM(count), 0) FROM log_aggregates", transaction: transaction,
                    cancellationToken: token)),
                await hookConnection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT(*) FROM log_entries", transaction: transaction, cancellationToken: token))));

        await ReapAsync(connection);
        await ReapAsync(connection);

        (await AggregateSumAsync(connection)).ShouldBe(4, "a second pass found nothing dead and must not count the rows again");
        (await LiveCountAsync(connection)).ShouldBe(0);

        atHook.ShouldNotBeEmpty("the between-point must run on the pass that has rows to roll up");
        atHook[0].Aggregate.ShouldBe(4,
            "the roll-up INSERT must run BEFORE the DELETE: at the between-point the aggregate holds every row");
        atHook[0].Live.ShouldBe(4, "the DELETE must run after the roll-up: at the between-point no live row is gone yet");
    }

    /// <summary>
    ///     The roll-up's <c>ON CONFLICT</c> arms, which only a SECOND pass into the SAME bucket reaches:
    ///     the bucket already holds an aggregate row and another dead row arrives. The aggregate must
    ///     accumulate — the count added, <c>first_seen_at</c> kept at the earliest row, <c>last_seen_at</c>
    ///     moved to the newest. A clause that replaces the count reports one row for the three it
    ///     summarises, and one that replaces <c>first_seen_at</c> forgets when the bucket began.
    /// </summary>
    [RetryFact]
    public async Task RunAsync_ASecondPassIntoTheSameBucket_AccumulatesTheRollUp()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();

        var earliest = Now.AddDays(-20);
        var middle = earliest.AddMinutes(30);
        var newest = earliest.AddMinutes(45);
        (earliest.ToUnixTimeSeconds() / 3600).ShouldBe(newest.ToUnixTimeSeconds() / 3600,
            "the fixture only reaches the ON CONFLICT arms if every row lands in one hour bucket");

        await SeedAsync(connection, earliest);
        await SeedAsync(connection, middle);

        await ReapAsync(connection);

        var afterFirstPass = await ReadTheOneAggregateAsync(connection);
        afterFirstPass.Count.ShouldBe(2, "the first pass rolls the two dead rows up");
        afterFirstPass.FirstSeenAt.ShouldBe(earliest.ToUnixTimeSeconds());

        // Still inside its window, and still dead: the same bucket gains a third row AFTER its
        // aggregate row exists, which is the only shape that fires the conflict clause.
        await SeedAsync(connection, newest);

        await ReapAsync(connection);

        var afterSecondPass = await ReadTheOneAggregateAsync(connection);
        afterSecondPass.Count.ShouldBe(3,
            "count = count + excluded.count: the second pass adds its row to the two already summarised");
        afterSecondPass.FirstSeenAt.ShouldBe(earliest.ToUnixTimeSeconds(),
            "first_seen_at = MIN(...): the bucket starts at its earliest row, never at the row that just arrived");
        afterSecondPass.LastSeenAt.ShouldBe(newest.ToUnixTimeSeconds(),
            "last_seen_at = MAX(...): the bucket ends at its newest row");
        (await LiveCountAsync(connection)).ShouldBe(0, "both passes rolled their rows up and then deleted them");
    }

    /// <summary>
    ///     A failure between the two statements rolls the roll-up back with the delete — the rows stay
    ///     live and the aggregate stays empty, so a retry re-rolls them exactly once.
    /// </summary>
    [RetryFact]
    public async Task RunAsync_CrashBetweenRollupAndDelete_LeavesBothUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        for (var i = 0; i < 3; i++)
        {
            await SeedAsync(connection, Now.AddDays(-20).AddMinutes(i));
        }

        LogRetentionService.TestOnlyBetweenRollupAndDeleteAsync.Value =
            (_, _, _) => throw new InvalidOperationException("crash between the roll-up and the delete");

        await Should.ThrowAsync<InvalidOperationException>(() => ReapAsync(connection));

        (await LiveCountAsync(connection)).ShouldBe(3, "the transaction rolled the delete back with the roll-up");
        (await AggregateSumAsync(connection)).ShouldBe(0, "the roll-up was rolled back too, so a retry cannot double-count");
    }

    /// <summary>Rows inside the live window are neither aggregated nor deleted.</summary>
    [RetryFact]
    public async Task RunAsync_InsideTheWindow_NeitherRollsUpNorDeletes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        await SeedAsync(connection, Now.AddDays(-2), category: "inside");
        await SeedAsync(connection, Now.AddDays(-13), category: "inside");
        await SeedAsync(connection, Now.AddDays(-15), category: "outside");

        await ReapAsync(connection);

        var survivors = await connection.QueryAsync<string>("SELECT category FROM log_entries ORDER BY recorded_at");
        survivors.ShouldBe(["inside", "inside"], "the 14-day live window keeps both rows inside it");
        (await AggregateSumAsync(connection)).ShouldBe(1, "only the row past the window was rolled up");
    }

    /// <summary>
    ///     The ceiling is the bound the window cannot give: a failure storm inside the 14-day window
    ///     would otherwise fill the bank. The oldest rows go first, and they go through the roll-up.
    /// </summary>
    [RetryFact]
    public async Task RunAsync_PastTheHardCeiling_DeletesOldestRolledUpRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        await SetSettingAsync(connection, LogConfigKeys.MaxRowsGlobal, "5");
        for (var i = 1; i <= 8; i++)
        {
            await SeedAsync(connection, Now.AddMinutes(-i), category: $"row-{i}");
        }

        var report = await ReapAsync(connection);

        (await LiveCountAsync(connection)).ShouldBe(5, "the live table must come back under its ceiling in the same pass");
        var survivors = await connection.QueryAsync<string>("SELECT category FROM log_entries ORDER BY recorded_at");
        survivors.ShouldBe(["row-5", "row-4", "row-3", "row-2", "row-1"], "the newest rows are the ones kept");
        (await AggregateSumAsync(connection)).ShouldBe(3, "the shed rows are rolled up before they are deleted, not dropped");
        report.OverflowRows.ShouldBe(3);
    }

    /// <summary>
    ///     The entry point the CLI's <c>logs prune</c> calls: one pass that reads the ceiling from
    ///     settings and leaves the aggregate standing after the live row it summarises is gone.
    /// </summary>
    [RetryFact]
    public async Task PruneAsync_RemovesRolledUpRowsAndLeavesTheAggregate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        for (var i = 0; i < 3; i++)
        {
            await SeedAsync(connection, Now.AddDays(-30).AddMinutes(i), category: "gone", appVersion: "1.2.3");
        }

        await SeedAsync(connection, Now.AddDays(-1), category: "kept");

        var report = await ReapAsync(connection);

        (await connection.QueryAsync<string>("SELECT category FROM log_entries")).ShouldBe(["kept"]);
        report.LiveRowsDeleted.ShouldBe(3);
        var aggregate = await connection.QuerySingleAsync<dynamic>(
            "SELECT count, app_version, first_seen_at, last_seen_at FROM log_aggregates");
        ((long)aggregate.count).ShouldBe(3, "the aggregate outlives the live rows it summarises");
        ((string)aggregate.app_version).ShouldBe("1.2.3", "MAX(app_version) is what satisfies the aggregate's NOT NULL column");
        ((long)aggregate.first_seen_at).ShouldBe(Now.AddDays(-30).ToUnixTimeSeconds());
        ((long)aggregate.last_seen_at).ShouldBe(Now.AddDays(-30).AddMinutes(2).ToUnixTimeSeconds());
    }

    /// <summary>The aggregate window (365 days) bounds the table the live window rolls into.</summary>
    [RetryFact]
    public async Task RunAsync_PrunesAggregatesPastTheAggregateWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO log_aggregates (bucket_start, level, event_id, category, exception_type, count, first_seen_at, last_seen_at, app_version) VALUES (@bucket, 'Error', 0, 'old', '', 1, @bucket, @bucket, '1.0.0')",
            new { bucket = Now.AddDays(-400).ToUnixTimeSeconds() });
        await connection.ExecuteAsync(
            "INSERT INTO log_aggregates (bucket_start, level, event_id, category, exception_type, count, first_seen_at, last_seen_at, app_version) VALUES (@bucket, 'Error', 0, 'recent', '', 1, @bucket, @bucket, '1.0.0')",
            new { bucket = Now.AddDays(-100).ToUnixTimeSeconds() });

        await ReapAsync(connection);

        (await connection.QueryAsync<string>("SELECT category FROM log_aggregates")).ShouldBe(["recent"]);
    }

    /// <summary>
    ///     The pass goes through the instance the job was given. A job that news its own service runs a
    ///     different one from the container's, so `logs prune` and the reaper can drift apart while every
    ///     behavioural test stays green.
    /// </summary>
    [RetryFact]
    public async Task ThePass_RunsThroughTheServiceTheJobWasGiven()
    {
        var ct = TestContext.Current.CancellationToken;
        var retention = new LogRetentionService(_time);
        var job = new LogRetentionJob(retention, NullLogger<LogRetentionJob>.Instance);
        await using var connection = await OpenAsync();
        await SeedAsync(connection, Now.AddDays(-20));

        await job.RunAsync(connection, ct);

        retention.PruneCalls.ShouldBe(1, "the pass must use the injected service, not a private copy");
    }

    /// <summary>
    ///     The job only deletes: it never leaves a row needing an embedding, so it reports no created
    ///     work and the pass sweeps nothing after it — and the runner stamps it in the ledger like the others.
    /// </summary>
    [RetryFact]
    public async Task TheJob_ReportsNoCreatedWork_AndIsStampedInTheMaintenanceLedger()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        await SeedAsync(connection, Now.AddDays(-20));

        var outcomes = await new MaintenanceJobRunner(_time, new NoOpMeasurementRecorder(),
                NullLogger<MaintenanceJobRunner>.Instance)
            .RunDueAsync(connection,
                [new LogRetentionJob(new LogRetentionService(_time), NullLogger<LogRetentionJob>.Instance)], ct);

        outcomes.Single().Ran.ShouldBeTrue();
        outcomes.Single().CreatedWork.ShouldBeFalse("a reaper never leaves a row needing an embedding");
        var runCount = await connection.ExecuteScalarAsync<long?>(
            "SELECT run_count FROM maintenance_jobs WHERE name = @name", new { name = LogRetentionJob.JobName });
        runCount.ShouldBe(1);
    }

    [RetryFact]
    public async Task RunAsync_OverTheCeiling_ReportsHowManyRowsTheTableHeld()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync();
        await SetSettingAsync(connection, LogConfigKeys.MaxRowsGlobal, "5");
        for (var i = 0; i < 11; i++)
        {
            await SeedAsync(connection, Now.AddMinutes(-i));
        }

        var logger = new FakeLogger<LogRetentionJob>();
        await new LogRetentionJob(new LogRetentionService(_time), logger).RunAsync(connection, ct);

        logger.Collector.GetSnapshot().Where(record => record.Id.Id == 981)
            .Select(record => record.Message)
            .ShouldContain(message => message.StartsWith("log_entries held 11 rows"));
    }

    private async Task<LogRetentionReport> ReapAsync(SqliteConnection connection) =>
        await new LogRetentionService(_time).PruneAsync(connection, TestContext.Current.CancellationToken);

    private async Task<SqliteConnection> OpenAsync() => await _factory.OpenBankAsync(TestContext.Current.CancellationToken);

    private static Task<int> SetSettingAsync(SqliteConnection connection, string key, string value) =>
        connection.ExecuteAsync("INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            new { key, value });

    private static Task<int> SeedAsync(SqliteConnection connection, DateTimeOffset recordedAt, string category = "Test.Category",
        string level = "Warning", int eventId = 980, string appVersion = "9.9.9", string? traceId = null) =>
        connection.ExecuteAsync(
            "INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, trace_id, app_version) VALUES (@recordedAt, @level, @eventId, @category, 'the message', NULL, @traceId, @appVersion)",
            new
            {
                recordedAt = recordedAt.ToUnixTimeSeconds(),
                level,
                eventId,
                category,
                appVersion,
                traceId
            });

    private static Task<long> LiveCountAsync(SqliteConnection connection) =>
        connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM log_entries");

    private static Task<long> AggregateSumAsync(SqliteConnection connection) =>
        connection.ExecuteScalarAsync<long>("SELECT COALESCE(SUM(count), 0) FROM log_aggregates");

    /// <summary>One aggregate row read as rows, so a second row for the same bucket fails loudly instead of summing silently.</summary>
    private static Task<AggregateRow> ReadTheOneAggregateAsync(SqliteConnection connection) =>
        connection.QuerySingleAsync<AggregateRow>(
            "SELECT count AS Count, first_seen_at AS FirstSeenAt, last_seen_at AS LastSeenAt FROM log_aggregates");

    private sealed record AggregateRow(long Count, long FirstSeenAt, long LastSeenAt);
}
