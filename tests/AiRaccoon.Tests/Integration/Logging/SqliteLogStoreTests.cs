using System.Globalization;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sync;
using Dapper;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;
using LogEntry = AiRaccoon.Core.Observability.LogEntry;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     SqliteLogStore's write path, all of it ADR-0156 (b), (g) and (h): a write-once settings
///     snapshot resolved with a SELECT and never <c>last_insert_rowid()</c> (stale on the conflict
///     path), no plaintext secret in the snapshot body or in a stored message, and every log row
///     naming a snapshot that exists.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class SqliteLogStoreTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = TestData.CreateTempRoot("airaccoon-log-store");
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteLogStore _store;

    public SqliteLogStoreTests()
    {
        var options = TestData.CreateInfrastructureOptions(_dataRoot);
        _factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
        _store = NewStore();
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    private SqliteLogStore NewStore() =>
        new(_factory, new AssemblyBuildStamp(typeof(SqliteLogStore).Assembly), new FakeTimeProvider(FixedNow));

    private async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken)
    {
        await using var connection = await _factory.OpenBankAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { key, value }, cancellationToken: cancellationToken));
    }

    private async Task<long> CountSnapshotsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _factory.OpenBankAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT COUNT(*) FROM log_settings_snapshots", cancellationToken: cancellationToken));
    }

    private async Task<string> ReadBodyAsync(long snapshotId, CancellationToken cancellationToken)
    {
        await using var connection = await _factory.OpenBankAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<string>(
            new CommandDefinition("SELECT body FROM log_settings_snapshots WHERE id = @snapshotId",
                new { snapshotId }, cancellationToken: cancellationToken)) ?? "";
    }

    [RetryFact]
    public async Task Snapshot_IsWriteOncePerDistinctSettingsState()
    {
        var ct = TestContext.Current.CancellationToken;
        await SetSettingAsync(EmbeddingSettingsKeys.Model, "model-one", ct);
        await SetSettingAsync("custom.flag", "on", ct);

        var first = await _store.GetOrCreateSnapshotAsync(ct);
        var repeated = await _store.GetOrCreateSnapshotAsync(ct);

        repeated.ShouldBe(first, "unchanged settings must resolve to the same snapshot, not a second row");
        (await CountSnapshotsAsync(ct)).ShouldBe(1);

        await SetSettingAsync(EmbeddingSettingsKeys.Model, "model-two", ct);

        var second = await _store.GetOrCreateSnapshotAsync(ct);

        second.ShouldNotBe(first, "a settings change is a distinct state and gets its own snapshot");
        (await CountSnapshotsAsync(ct)).ShouldBe(2);

        // Back to the FIRST state: the lookup is by the settings hash, so this must resolve the
        // ORIGINAL row. A resolver that answers "the newest snapshot" is indistinguishable from a
        // correct one until an older state is asked for a second time — which is ADR-0156 (g).
        await SetSettingAsync(EmbeddingSettingsKeys.Model, "model-one", ct);

        var reverted = await _store.GetOrCreateSnapshotAsync(ct);

        reverted.ShouldBe(first,
            "returning to the first settings state resolves the FIRST snapshot, not the newest one");
        (await CountSnapshotsAsync(ct)).ShouldBe(2, "a state that is already recorded inserts no row");

        await _store.SaveBatchAsync(
        [
            new LogEntry(FixedNow, "Error", 900, "Test.Category", "first state", AppVersion: "1.0.0", SnapshotId: first),
            new LogEntry(FixedNow, "Warning", 901, "Test.Category", "second state", AppVersion: "1.0.0", SnapshotId: second)
        ], ct);

        await using var connection = await _factory.OpenBankAsync(ct);
        var unresolved = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM log_entries e LEFT JOIN log_settings_snapshots s ON s.id = e.snapshot_id WHERE s.id IS NULL",
                cancellationToken: ct));
        unresolved.ShouldBe(0, "every stored log row's snapshot_id must resolve to a snapshot row");

        var stamped = (await connection.QueryAsync<long>(new CommandDefinition(
            "SELECT snapshot_id FROM log_entries ORDER BY id", cancellationToken: ct))).ToList();
        stamped.ShouldBe([first, second], "each row carries the settings state it was written under");
    }

    /// <summary>
    ///     The <c>last_insert_rowid()</c> trap (ADR-0156 (g)): after <c>INSERT ... ON CONFLICT DO
    ///     NOTHING</c> the rowid still names a previous insert on that connection, so a store that
    ///     read it would stamp the wrong id — or 0 on a fresh connection. Two settings states exist and
    ///     every racer asks for the OLDER one, so an answer taken from the newest row, or from a pooled
    ///     connection's stale rowid, names the newer state: only a hash-keyed SELECT returns A's id.
    /// </summary>
    [RetryFact]
    public async Task Snapshot_OnAConcurrentRepeatedFlush_ResolvesTheExistingId()
    {
        var ct = TestContext.Current.CancellationToken;
        await SetSettingAsync(EmbeddingSettingsKeys.Model, "state-a", ct);
        var stateAId = await _store.GetOrCreateSnapshotAsync(ct);
        stateAId.ShouldBeGreaterThan(0, "a resolved snapshot id is the inserted row's id, never a stale rowid");

        await SetSettingAsync(EmbeddingSettingsKeys.Model, "state-b", ct);
        var stateBId = await _store.GetOrCreateSnapshotAsync(ct);
        stateBId.ShouldNotBe(stateAId, "the fixture needs two rows, or an answer taken from the newest one looks right");

        // Back to A: the racers ask for the state that already exists AND is not the newest row.
        await SetSettingAsync(EmbeddingSettingsKeys.Model, "state-a", ct);

        var racers = Enumerable.Range(0, 4).Select(_ => NewStore()).ToList();

        var ids = await Task.WhenAll(racers.Select(racer =>
            Task.Run(() => racer.GetOrCreateSnapshotAsync(ct), ct)));

        ids.ShouldAllBe(id => id == stateAId,
            "every flush racing the same settings state resolves the snapshot that state's hash names");
        ids.ShouldNotContain(stateBId,
            "state B's id is what a stale rowid or a newest-row lookup answers with; the request was state A");
        (await CountSnapshotsAsync(ct)).ShouldBe(2, "a repeated flush must not insert a second snapshot for either state");

        await using var connection = await _factory.OpenBankAsync(ct);
        var storedIds = (await connection.QueryAsync<long>(new CommandDefinition(
            "SELECT id FROM log_settings_snapshots ORDER BY id", cancellationToken: ct))).ToList();
        storedIds.ShouldBe([stateAId, stateBId], "two distinct states are two rows, and the four racers added none");
    }

    /// <summary>
    ///     ADR-0156 (g)/(h): <c>sync.accessKey</c>, <c>sync.secretKey</c>,
    ///     <c>sync.connectionString</c> and <c>embedding.apiKey</c> are stored as the key plus a hash
    ///     of the value — the last one ends in neither "accessKey" nor "secretKey", so suffix matching
    ///     alone would miss it.
    /// </summary>
    [RetryFact]
    public async Task Snapshot_StoresNoPlaintextSecret()
    {
        var ct = TestContext.Current.CancellationToken;
        var secrets = new[]
        {
            "AKIA-s3-access-key-value",
            "s3-secret-key-value-1234567890",
            "Server=tcp:bank.example.net;Password=hunter2",
            "sk-live-embedding-key"
        };

        await SetSettingAsync(SyncSettingsKeys.AccessKey, secrets[0], ct);
        await SetSettingAsync(SyncSettingsKeys.SecretKey, secrets[1], ct);
        await SetSettingAsync(SyncSettingsKeys.ConnectionString, secrets[2], ct);
        await SetSettingAsync(EmbeddingSettingsKeys.ApiKey, secrets[3], ct);
        await SetSettingAsync(SyncSettingsKeys.Bucket, "visible-bucket", ct);

        var snapshotId = await _store.GetOrCreateSnapshotAsync(ct);
        var body = await ReadBodyAsync(snapshotId, ct);

        foreach (var secret in secrets)
        {
            body.ShouldNotContain(secret, Case.Sensitive,
                "a secret value must never be written into the snapshot body in plaintext");
            body.ShouldContain(ContentHash.OfValue(secret), Case.Sensitive,
                "the secret row is still identifiable: the key plus a hash of the value");
        }

        body.ShouldContain(SyncSettingsKeys.SecretKey);
        body.ShouldContain(EmbeddingSettingsKeys.ApiKey);
        body.ShouldContain("visible-bucket", Case.Sensitive,
            "a non-secret setting keeps its value, so the snapshot still says what was configured");
    }

    /// <summary>
    ///     ADR-0156 (h): redaction by key alone cannot reach a secret value embedded in a message or a
    ///     stack trace — a connection string inside a SqliteException is the case that motivated it.
    /// </summary>
    [RetryFact]
    public async Task Message_CarryingASecretValue_IsScrubbed()
    {
        var ct = TestContext.Current.CancellationToken;
        const string connectionString = "Server=tcp:secret-host.database.windows.net;Password=hunter2";
        const string apiKey = "sk-live-abcdef123456";

        await SetSettingAsync(SyncSettingsKeys.ConnectionString, connectionString, ct);
        await SetSettingAsync(EmbeddingSettingsKeys.ApiKey, apiKey, ct);
        var snapshotId = await _store.GetOrCreateSnapshotAsync(ct);

        await _store.SaveBatchAsync(
        [
            new LogEntry(FixedNow, "Error", 902, "Microsoft.Data.Sqlite",
                $"cannot open: {connectionString}",
                ExceptionType: "Microsoft.Data.Sqlite.SqliteException",
                ExceptionText:
                $"Microsoft.Data.Sqlite.SqliteException: cannot open {connectionString}\n   at Store.Open()\nkey={apiKey}",
                AppVersion: "1.0.0",
                SnapshotId: snapshotId)
        ], ct);

        await using var connection = await _factory.OpenBankAsync(ct);
        var row = await connection.QuerySingleAsync(
            "SELECT message, exception_text FROM log_entries WHERE event_id = 902");

        var message = (string)row.message;
        var exceptionText = (string)row.exception_text;

        // The three facts of the secret, each asserted on its own: "hunter2 is gone" is satisfied by
        // a scrub that redacts only the password, and the connection string is the whole secret —
        // host included, because the host is the part an operator can act on.
        message.ShouldNotContain(connectionString, Case.Sensitive,
            "the whole connection string is the secret value; a password-only scrub leaves the rest in place");
        message.ShouldNotContain("secret-host.database.windows.net", Case.Sensitive,
            "the host is part of the secret and is on its own enough to reach the server");
        message.ShouldNotContain("hunter2", Case.Sensitive);
        message.ShouldContain("[redacted]", Case.Sensitive);
        message.ShouldContain("cannot open", Case.Sensitive, "the diagnostic part that is not secret survives");

        exceptionText.ShouldNotContain(apiKey, Case.Sensitive);
        exceptionText.ShouldNotContain(connectionString, Case.Sensitive);
        exceptionText.ShouldNotContain("secret-host.database.windows.net", Case.Sensitive);
        exceptionText.ShouldNotContain("hunter2", Case.Sensitive);
        exceptionText.ShouldContain("[redacted]", Case.Sensitive);
        exceptionText.ShouldContain("   at ", Case.Sensitive);
    }

    /// <summary>
    ///     The schema says <c>app_version NOT NULL</c>; a real entry never carries null.
    /// </summary>
    [RetryFact]
    public async Task SaveBatchAsync_WithoutAnAppVersion_StampsTheBuildVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var expected = new AssemblyBuildStamp(typeof(SqliteLogStore).Assembly).Version;
        expected.ShouldNotBeNullOrWhiteSpace();

        await _store.SaveBatchAsync(
            [new LogEntry(FixedNow, "Error", 903, "Test.Category", "no version supplied")], ct);

        await using var connection = await _factory.OpenBankAsync(ct);
        var stored = await connection.ExecuteScalarAsync<string>(
            new CommandDefinition("SELECT app_version FROM log_entries WHERE event_id = 903", cancellationToken: ct));
        stored.ShouldBe(expected);
    }

    /// <summary>
    ///     ADR-0156 (c) promises the ceiling is enforced <b>at admission</b>, not only by the reaper.
    ///     The arithmetic is why: a pass admits 2,000 rows every 30 s and the reaper runs every two
    ///     hours, so a sink that only counted on the reaper's schedule would hold up to ~480,000 live
    ///     rows — nine times the 50,000-row ceiling — before the ceiling was ever applied. The oldest
    ///     rows go first, so the failure that just happened is the one that survives.
    /// </summary>
    [RetryFact]
    public async Task SaveBatchAsync_AtTheCeiling_ShedsTheOldestRowsAndKeepsTheNewestBatch()
    {
        var ct = TestContext.Current.CancellationToken;
        const int cap = 10;
        const int alreadyLive = cap + 5;
        const int batchSize = 3;
        await SetSettingAsync(LogConfigKeys.MaxRowsGlobal, cap.ToString(CultureInfo.InvariantCulture), ct);

        // Seeded directly: the store is the thing under test, so it must not be the thing that
        // builds the over-ceiling state the test measures it against.
        for (var i = 0; i < alreadyLive; i++)
        {
            await ExecuteAsync(ct,
                """
                INSERT INTO log_entries (recorded_at, level, event_id, category, message, app_version)
                VALUES (@recordedAt, 'Warning', 900, 'Test.Category', @message, '1.0.0')
                """,
                new
                {
                    recordedAt = FixedNow.AddSeconds(-alreadyLive + i).ToUnixTimeSeconds(),
                    message = $"seed-{i}"
                });
        }

        await _store.SaveBatchAsync(
        [
            .. Enumerable.Range(0, batchSize).Select(i =>
                new LogEntry(FixedNow, "Error", 901, "Test.Category", $"batch-{i}", AppVersion: "1.0.0"))
        ], ct);

        var live = await ReadLiveRowsAsync(ct);

        live.Count.ShouldBe(cap,
            "the ceiling is a bound on the live table, not a number the reaper reads two hours later");
        live.ShouldContain($"batch-{batchSize - 1}", "the failure that just happened is the survivor");
        for (var i = 0; i < batchSize; i++)
        {
            live.ShouldContain($"batch-{i}");
        }

        for (var i = 0; i < alreadyLive - (cap - batchSize); i++)
        {
            live.ShouldNotContain($"seed-{i}", "the shed rows are the oldest ones, never the newest");
        }
    }

    [RetryFact]
    public async Task SaveBatchAsync_UnderTheCeiling_ShedsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await SetSettingAsync(LogConfigKeys.MaxRowsGlobal, "10", ct);
        await ExecuteAsync(ct,
            """
            INSERT INTO log_entries (recorded_at, level, event_id, category, message, app_version)
            VALUES (@recordedAt, 'Warning', 900, 'Test.Category', 'seed-0', '1.0.0')
            """,
            new { recordedAt = FixedNow.AddSeconds(-5).ToUnixTimeSeconds() });

        await _store.SaveBatchAsync(
            [new LogEntry(FixedNow, "Error", 901, "Test.Category", "batch-0", AppVersion: "1.0.0")], ct);

        (await ReadLiveRowsAsync(ct)).ShouldBe(["seed-0", "batch-0"],
            "a batch that still fits sheds nothing — the ceiling must not delete below itself");
    }

    /// <summary>
    ///     One transaction per 500-row chunk is the point of the chunking: a failure on a later chunk
    ///     must leave the rows that already committed in the table, and report them as committed so the
    ///     flusher drops only the unwritten remainder. The third chunk carries a row the
    ///     <c>level</c> CHECK refuses (Information is unrepresentable), which is a real write failure
    ///     and needs no fault injection.
    /// </summary>
    [RetryFact]
    public async Task SaveBatchAsync_FailingOnALaterChunk_ReportsTheCommittedPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var entries = Enumerable.Range(0, SqliteLogStore.RowsPerChunk * 2 + 1)
            .Select(i => new LogEntry(FixedNow,
                i == SqliteLogStore.RowsPerChunk * 2 ? "Information" : "Error",
                900, "Test.Category", $"row-{i}", AppVersion: "1.0.0"))
            .ToList();

        var result = await _store.SaveBatchAsync(entries, ct);

        result.Committed.ShouldBe(SqliteLogStore.RowsPerChunk * 2,
            "the first two chunks committed before the third failed; they are not part of the loss");
        result.Failure.ShouldNotBeNull();

        await using var connection = await _factory.OpenBankAsync(ct);
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM log_entries", cancellationToken: ct))).ShouldBe(SqliteLogStore.RowsPerChunk * 2,
            "a failed chunk rolls back only itself: the committed prefix is still stored");
    }

    private async Task ExecuteAsync(CancellationToken ct, string sql, object? parameters = null)
    {
        await using var connection = await _factory.OpenBankAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    [RetryFact]
    public async Task SaveBatchAsync_OverTheCeiling_RollsTheShedRowsUpBeforeDeletingThem()
    {
        var ct = TestContext.Current.CancellationToken;
        await SetSettingAsync(LogConfigKeys.MaxRowsGlobal, "10", ct);

        await _store.SaveBatchAsync(Batch("old"), ct);
        await _store.SaveBatchAsync(Batch("new"), ct);

        await using var connection = await _factory.OpenBankAsync(ct);
        var rolledUp = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COALESCE(SUM(count), 0) FROM log_aggregates", cancellationToken: ct));
        rolledUp.ShouldBe(10, "every row the ceiling sheds must be counted before it is deleted");
        (await ReadLiveRowsAsync(ct)).ShouldAllBe(message => message.StartsWith("new"));

        static LogEntry[] Batch(string prefix) =>
        [
            .. Enumerable.Range(0, 10).Select(i =>
                new LogEntry(FixedNow, "Error", 901, "Test.Category", $"{prefix}-{i}", AppVersion: "1.0.0"))
        ];
    }

    private async Task<IReadOnlyList<string>> ReadLiveRowsAsync(CancellationToken ct)
    {
        await using var connection = await _factory.OpenBankAsync(ct);
        return
        [
            .. await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT message FROM log_entries ORDER BY recorded_at, id", cancellationToken: ct))
        ];
    }
}
