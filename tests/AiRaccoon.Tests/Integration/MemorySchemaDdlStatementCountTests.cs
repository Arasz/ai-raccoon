using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Shouldly;
using SQLitePCL;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration;

/// <summary>
///     Counts the SQLite statements <see cref="MemorySchema.EnsureAsync" /> executes, via
///     <c>sqlite3_trace</c> on the real connection handle — not by splitting the <c>Ddl</c> source
///     string, which would misparse the trigger bodies' embedded semicolons. Pins both sides of
///     ADR-0075's digest gate: 6 statements when the digest matches (4 gate/repair reads + the S7
///     watches probe + the ADR-0124 vec-trigger-body probe), 58 in the block when it does not.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class MemorySchemaDdlStatementCountTests
{
    [RetryFact]
    public async Task EnsureAsync_WhenTheDigestMatches_SkipsTheDdlBlockEntirely()
    {
        await using var connection = await OpenAsync();

        // First open: fresh bank, runs Ddl and stamps both CurrentVersion and the schema digest.
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var statements = await TraceAsync(connection);

        // The whole point of the gate: an install past its first run pays 6 cheap reads, not the full block.
        CountDdl(statements).ShouldBe(0, Report(statements));
        statements.Count(s => !s.StartsWith("-- PRAGMA table_xinfo=", StringComparison.Ordinal)).ShouldBe(6, Report(statements));
    }

    /// <summary>
    ///     58 = the pre-code-corpus 42 plus the corpus's Ddl (code_entries/code_fts/vec_code,
    ///     trigger families, indexes, and the idx_code_entries_path DROP), plus 1 for the
    ///     ADR-0089 <c>projects</c> table, plus 1 for the WP12 <c>watch_digest_claims</c> table,
    ///     plus 1 for the Package-D <c>project_id_aliases</c> table, plus 1 for
    ///     <c>idx_entries_project_path</c> (the index-seek path cascades).
    ///     The project-scoped tombstone repair moved to the v11 ladder step (MigrateToV11Async)
    ///     and no longer runs in the digest-gated Ddl block.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_WhenTheDigestIsStale_RunsTheDdlBlock()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        // A bank that predates the digest gate reads application_id = 0, which is what every
        // real bank looked like before ADR-0075 — so this is the cost the gate removes.
        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA application_id = 0", cancellationToken: TestContext.Current.CancellationToken));

        var statements = await TraceAsync(connection);

        // 39 measured at ADR-0075, +1 model_migration (ADR-0076), +1 repair_requests, +1
        // promotion_queue_prune_requests, +14 the code corpus (ADR-0085: code_entries + code_fts +
        // vec_code, their trigger families, indexes, and the idx_code_entries_path DROP), +1 the
        // ADR-0089 projects table, +1 the WP12 watch_digest_claims table, +1 the Stage-1
        // search_quality.result_features ensure (P6b — fires only when the column is absent;
        // its probes are excluded from the count above), +3 the v13 repair_requests.map_json
        // ensure (ADR-0099: sqlite_master probe + pragma_table_info probe + ALTER TABLE when
        // the column is absent), +1 the Package-D project_id_aliases table (a single
        // CREATE TABLE IF NOT EXISTS — no column ensure needed), +2 the P2-B
        // EnsureCodeFtsIdentifiersAsync skip check (docs/adr/0109: a single
        // pragma_table_info('code_fts') probe traced twice — the query and its synthetic PRAGMA
        // notification, same as every other pragma probe in this trace); its sibling
        // EnsureCodeIdentifiersColumnAsync reuses code_entries's table/column names, so its own
        // probes fall under the existing code_entries exclusion above and add nothing here. The
        // project-scoped tombstone repair (5 statements) moved to MigrateToV11Async in the
        // version ladder. +3 the ADR-0119 entries.embed_attempts ensure (sqlite_master probe +
        // pragma_table_info probe traced twice; the column is already there, so no ALTER). +2 the
        // ADR-0121 watch_files.size ensure (one pragma_table_info probe traced twice; watch_files
        // is always created by the block itself, so there is no sqlite_master probe).
        // +3 the ADR-0141 entry-kind ensure (sqlite_master probe + pragma_table_info probe traced
        // twice), because the typed vec trigger bodies name the kind column, so it has to exist
        // before the Ddl installs them.
        // Native decision tables, indexes, and search triggers add 34 measured statements.
        // +7 the ADR-0156 log sink: log_entries, log_aggregates and log_settings_snapshots,
        // plus idx_log_entries_recorded_at, idx_log_entries_trace_id,
        // idx_log_entries_level_time and idx_log_aggregates_bucket.
        // +2 the ADR-0168 watch_files.mtime ensure, the same shape as ADR-0121's size add: one
        // pragma_table_info probe traced twice, and no ALTER on a bank the block just created.
        CountDdl(statements).ShouldBe(117, Report(statements));
    }

    private static async Task<List<string>> TraceAsync(SqliteConnection connection)
    {
        var statements = new List<string>();
        strdelegate_trace tracer = (_, sql) => statements.Add(sql);
        raw.sqlite3_trace(connection.Handle, tracer, null);
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        raw.sqlite3_trace(connection.Handle, (strdelegate_trace?)null, null);
        return statements;
    }

    /// <summary>Everything the trace saw that is not the version read, digest read/stamp, or a repair probe.</summary>
    private static int CountDdl(List<string> statements) =>
        statements.Count
        - statements.Count(s => s.Contains("PRAGMA user_version", StringComparison.Ordinal))
        - statements.Count(s => s.Contains("PRAGMA application_id", StringComparison.Ordinal))
        - statements.Count(s => s.Contains("watch.scope.", StringComparison.Ordinal))
        - statements.Count(s =>
            s.Contains("type = 'trigger' AND name = 'promotion_queue_entries_ad'", StringComparison.Ordinal))
        // ADR-0124 vec-trigger-body probe: one read for both vec triggers and the columns of
        // the tables they belong to (ADR-0141 reads the tables' shape in the same read), unconditional
        // on every open — a repair probe on both sides of the digest gate, like the one above:
        - statements.Count(s => s.Contains("name IN ('vec_entries_au','vec_structure_au')", StringComparison.Ordinal))
        // ...and the trace markers sqlite emits for the pragma_table_xinfo table-valued call inside it
        // (comments, not statements: the probe is still one read):
        - statements.Count(s => s.StartsWith("-- PRAGMA table_xinfo=", StringComparison.Ordinal))
        // code-corpus probes: S2 column ensure (digest-mismatch branch only) + the S7
        // watch-overlap prune's watches read, demoted off the v11 ladder to an unconditional
        // every-open step:
        - statements.Count(s => s.Contains("name = 'code_entries'", StringComparison.Ordinal))
        - statements.Count(s => s.Contains("table_info('code_entries')", StringComparison.Ordinal))
        - statements.Count(s => s.Contains("table_info='code_entries'", StringComparison.Ordinal))
        // P6b column ensure (digest-mismatch branch only), same treatment as S2 above:
        - statements.Count(s => s.Contains("name = 'search_quality'", StringComparison.Ordinal))
        - statements.Count(s => s.Contains("table_info('search_quality')", StringComparison.Ordinal))
        - statements.Count(s => s.Contains("FROM watches", StringComparison.Ordinal));

    private static string Report(List<string> statements) => $"{statements.Count} statements traced, {CountDdl(statements)} of them Ddl:\n{string.Join("\n---\n", statements)}";

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        connection.EnableExtensions();
        connection.LoadVector();
        return connection;
    }
}
