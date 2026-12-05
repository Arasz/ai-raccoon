using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration;

/// <summary>
///     ADR-0011: the bank carries its schema shape in `PRAGMA user_version` instead of
///     re-deriving it from a column-and-index probe on every open.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class MemorySchemaVersionTests
{
    // The pre-v2 shape: no chunk_index/total_chunks, no ctx partition key on vec_entries/vec_structure.
    private const string V1Ddl = """
                                 CREATE TABLE workspaces (
                                     id TEXT PRIMARY KEY,
                                     project_id TEXT NOT NULL,
                                     status TEXT NOT NULL,
                                     created_at INTEGER NOT NULL
                                 );

                                 CREATE TABLE entries (
                                     id INTEGER PRIMARY KEY,
                                     hash TEXT,
                                     path TEXT,
                                     value TEXT,
                                     source_file TEXT,
                                     section TEXT,
                                     scope TEXT CHECK(scope IN ('shared','project','custom')) NULL,
                                     project_id TEXT NULL,
                                     context_label TEXT NULL,
                                     workspace_id TEXT NULL,
                                     agent_id TEXT NULL,
                                     created_at INTEGER NOT NULL,
                                     updated_at INTEGER NOT NULL,
                                     access_count INTEGER NOT NULL DEFAULT 0,
                                     last_accessed_at INTEGER NULL,
                                     rating REAL NOT NULL DEFAULT 0.5,
                                     ttl_days INTEGER NULL,
                                     embed_state TEXT NOT NULL DEFAULT 'pending' CHECK(embed_state IN ('pending','embedded')),
                                     embedding BLOB NULL,
                                     heading_path TEXT NULL,
                                     structure_embedding BLOB NULL
                                 );

                                 CREATE VIRTUAL TABLE entries_fts USING fts5(
                                     value, source_file, section, content='entries', content_rowid='id'
                                 );

                                 CREATE TRIGGER entries_fts_ai AFTER INSERT ON entries BEGIN
                                     INSERT INTO entries_fts(rowid, value, source_file, section)
                                     VALUES (new.id, new.value, new.source_file, new.section);
                                 END;

                                 CREATE UNIQUE INDEX uq_entries_shared_bucket
                                     ON entries(path, hash) WHERE scope = 'shared';
                                 CREATE UNIQUE INDEX uq_entries_committed_bucket
                                     ON entries(path, hash, project_id, scope, COALESCE(context_label, ''))
                                     WHERE scope IN ('project', 'custom');
                                 """;

    [RetryFact]
    public async Task EnsureAsync_OnAFreshBank_StampsTheCurrentVersion()
    {
        await using var connection = await OpenAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    [RetryFact]
    public async Task EnsureAsync_OnAnUnstampedBank_RunsTheLadder_ThenStamps()
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(new CommandDefinition("""
                                                            CREATE TABLE entries (
                                                                id INTEGER PRIMARY KEY,
                                                                hash TEXT,
                                                                path TEXT,
                                                                value TEXT,
                                                                scope TEXT NULL,
                                                                project_id TEXT NULL,
                                                                context_label TEXT NULL,
                                                                workspace_id TEXT NULL,
                                                                agent_id TEXT NULL,
                                                                created_at INTEGER NOT NULL,
                                                                updated_at INTEGER NOT NULL,
                                                                access_count INTEGER NOT NULL DEFAULT 0,
                                                                last_accessed_at INTEGER NULL,
                                                                rating REAL NOT NULL DEFAULT 0.5,
                                                                ttl_days INTEGER NULL,
                                                                embed_state TEXT NOT NULL DEFAULT 'pending',
                                                                embedding BLOB NULL
                                                            );
                                                            """, cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var columns = await ColumnsAsync(connection, "entries");
        columns.ShouldContain("source_file");
        columns.ShouldContain("structure_embedding");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>Observed through the bucket index, which only the ladder creates on an existing bank.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAStampedBank_SkipsTheLadder()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP INDEX uq_entries_shared_bucket",
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await IndexExistsAsync(connection, "uq_entries_shared_bucket"))
            .ShouldBeFalse("a stamped bank must not pay for the ladder's probes again");
    }

    /// <summary>The same witness from the other side: an unstamped bank does run the step.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAnUnstampedBank_MovesTheLegacyIngestScopeKeys()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("""
                                                            INSERT INTO settings(key, value) VALUES ('watch.scope.acme', '[]');
                                                            PRAGMA user_version = 0;
                                                            """, cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await SettingExistsAsync(connection, "watch.scope.acme")).ShouldBeFalse();
        (await SettingExistsAsync(connection, "ingest.scope.acme")).ShouldBeTrue();
    }

    /// <summary>docs/plans/2026-08-08-search-knn-perf.md §3.2: the v2 ladder step persists chunk_index/total_chunks and repartitions vec_entries/vec_structure.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV1Bank_AddsChunkColumns_AndBackfillsThem()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection,
            ("h1", "doc.md", "project", "acme", null, null, "doc.md", true),
            ("h2", "doc.md", "project", "acme", null, null, "doc.md", true));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var columns = await ColumnsAsync(connection, "entries");
        columns.ShouldContain("chunk_index");
        columns.ShouldContain("total_chunks");

        var rows = (await connection.QueryAsync<(string Hash, int ChunkIndex, int TotalChunks)>(
                new CommandDefinition(
                    "SELECT hash AS Hash, chunk_index AS ChunkIndex, total_chunks AS TotalChunks FROM entries ORDER BY id",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToList();
        rows.ShouldBe([("h1", 0, 2), ("h2", 1, 2)]);
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     A v1 bank must leave the full ladder with the current partitioned shape, cosine distance,
    ///     and embedded rows only.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV1Bank_RebuildsVecEntries_WithCtxAndCosine_HoldingEmbeddedRowsOnly()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection,
            ("h1", "a.md", "project", "acme", null, null, "a.md", true),
            ("h2", "b.md", "project", "acme", null, null, "b.md", false));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var sql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'vec_entries'",
                cancellationToken: TestContext.Current.CancellationToken));
        sql.ShouldNotBeNull();
        sql.ShouldContain("ctx");
        sql.Contains("partition key", StringComparison.OrdinalIgnoreCase).ShouldBeTrue(
            "the ladder rebuilds vec_entries using the current partition-key shape");
        sql.ShouldContain("distance_metric=cosine");

        var vecCount = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT count(*) FROM vec_entries", cancellationToken: TestContext.Current.CancellationToken));
        vecCount.ShouldBe(1, "only the embedded row should have made it into the rebuilt table");
    }

    [RetryFact]
    public async Task EnsureAsync_OnAV1Bank_WithANonDefaultDimension_PreservesItThroughTheRebuild()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection, dimension: 256, ("h1", "a.md", "project", "acme", null, null, "a.md", true));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var sql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'vec_entries'",
                cancellationToken: TestContext.Current.CancellationToken));
        sql.ShouldNotBeNull();
        sql.ShouldContain("float[256]");
    }

    /// <summary>The encoding lives in two languages (SQL trigger, C# builder); this is the check that they cannot silently diverge.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV1Bank_TriggerComputedCtx_MatchesTheCSharpBuilder_ForEveryContextShape()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection,
            ("h-shared", "shared/a.md", "shared", "acme", null, null, null, true),
            ("h-project", "p.md", "project", "acme", null, null, null, true),
            ("h-custom", "c.md", "custom", "acme", "my-label", null, null, true),
            ("h-workspace", "w.md", null, "acme", null, "ws-1", null, true));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var rows = (await connection.QueryAsync<(string Hash, string Ctx)>(
                new CommandDefinition(
                    "SELECT e.hash AS Hash, v.ctx AS Ctx FROM vec_entries v JOIN entries e ON e.id = v.rowid",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToDictionary(r => r.Hash, r => r.Ctx, StringComparer.Ordinal);

        rows["h-shared"].ShouldBe(MemorySql.ContextKeyFor(ContextNaming.SharedContext, "acme"));
        rows["h-project"].ShouldBe(MemorySql.ContextKeyFor(ContextNaming.ProjectContext("acme"), "acme"));
        rows["h-custom"].ShouldBe(MemorySql.ContextKeyFor("my-label", "acme"));
        rows["h-workspace"].ShouldBe(MemorySql.ContextKeyFor(ContextNaming.WorkspaceContext("ws-1"), "acme"));
    }

    [RetryFact]
    public async Task EnsureAsync_TwiceOnAV1Bank_TheSecondCallSkipsTheLadder()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection, ("h1", "a.md", "project", "acme", null, null, "a.md", true));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        // Witness a v2-shaped bank whose ladder truly stopped running: replace vec_entries with
        // a stub table a second ladder pass would repopulate, and prove it stays untouched.
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP TABLE vec_entries; CREATE TABLE vec_entries (rowid INTEGER PRIMARY KEY, ctx TEXT, embedding BLOB);",
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var count = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT count(*) FROM vec_entries", cancellationToken: TestContext.Current.CancellationToken));
        count.ShouldBe(0, "a stamped v2 bank must not re-run the rebuild");
    }

    [RetryFact]
    public async Task EnsureAsync_V2Migration_IsReentrant_AfterASimulatedMidRebuildCrash()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection, ("h1", "a.md", "project", "acme", null, null, "a.md", true));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        // A crash between the v2 step's COMMIT and the stamp would leave the bank exactly here:
        // rebuilt, but still reporting version 1 on the next open.
        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA user_version = 1", cancellationToken: TestContext.Current.CancellationToken));

        await Should.NotThrowAsync(() => MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken));

        var vecCount = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT count(*) FROM vec_entries", cancellationToken: TestContext.Current.CancellationToken));
        vecCount.ShouldBe(1, "a re-run of the rebuild must not duplicate rows");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     An old binary opening a bank a newer binary already migrated must refuse to write
    ///     rather than silently no-op through write paths that skip that schema's maintenance.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_WhenStoredVersionIsAheadOfCurrent_ThrowsNamingBothVersions()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        var aheadVersion = MemorySchema.CurrentVersion + 1;
        await connection.ExecuteAsync(new CommandDefinition(
            $"PRAGMA user_version = {aheadVersion}", cancellationToken: TestContext.Current.CancellationToken));

        var exception = await Should.ThrowAsync<UnsupportedSchemaVersionException>(() => MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken));

        exception.Message.ShouldContain(aheadVersion.ToString());
        exception.Message.ShouldContain(MemorySchema.CurrentVersion.ToString());
    }

    /// <summary>
    ///     docs/plans/2026-08-08-search-knn-perf.md §3.3: the v3 ladder step heals rows an old
    ///     pre-guard binary wrote into a v2 bank without running the write-path chunk recompute,
    ///     leaving chunk_index/total_chunks at their 0/0 defaults.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV2Bank_WithDriftedChunkColumns_HealsThemBankWide()
    {
        await using var connection = await OpenAsync();
        // Simulate the drift: three chunks land with their column defaults untouched, and the
        // bank is forced back to reporting v2 so EnsureAsync sees it as needing the v3 step.
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO entries (hash, path, value, source_file, scope, project_id, created_at, updated_at, embed_state)
            VALUES ('h1', 'doc.md', 'chunk 1', 'doc.md', 'project', 'acme', 1, 1, 'pending'),
                   ('h2', 'doc.md', 'chunk 2', 'doc.md', 'project', 'acme', 1, 1, 'pending'),
                   ('h3', 'doc.md', 'chunk 3', 'doc.md', 'project', 'acme', 1, 1, 'pending');
            PRAGMA user_version = 2;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var rows = (await connection.QueryAsync<(string Hash, int ChunkIndex, int TotalChunks)>(
                new CommandDefinition(
                    "SELECT hash AS Hash, chunk_index AS ChunkIndex, total_chunks AS TotalChunks FROM entries WHERE source_file = 'doc.md' ORDER BY id",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToList();
        rows.ShouldBe([("h1", 0, 3), ("h2", 1, 3), ("h3", 2, 3)]);
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    [RetryFact]
    public async Task EnsureAsync_OnAStampedV3Bank_SkipsTheRecomputeStep()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO entries (hash, path, value, source_file, scope, project_id, created_at, updated_at, embed_state)
            VALUES ('h1', 'doc.md', 'chunk 1', 'doc.md', 'project', 'acme', 1, 1, 'pending'),
                   ('h2', 'doc.md', 'chunk 2', 'doc.md', 'project', 'acme', 1, 1, 'pending');
            UPDATE entries SET chunk_index = 99, total_chunks = 99 WHERE hash = 'h1';
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var chunkIndex = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT chunk_index FROM entries WHERE hash = 'h1'",
                cancellationToken: TestContext.Current.CancellationToken));
        chunkIndex.ShouldBe(99, "a stamped v3 bank must not re-run the bank-wide recompute");
    }

    /// <summary>A v1 bank migrates straight through v2 and v3 in one open — reuses the v1 seed harness rather than hand-writing a v2 fixture.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV1Bank_RunsTheFullLadderThroughV3()
    {
        await using var connection = await OpenAsync();
        await SeedV1BankAsync(connection,
            ("h1", "doc.md", "project", "acme", null, null, "doc.md", true),
            ("h2", "doc.md", "project", "acme", null, null, "doc.md", true));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
        var rows = (await connection.QueryAsync<(string Hash, int ChunkIndex, int TotalChunks)>(
                new CommandDefinition(
                    "SELECT hash AS Hash, chunk_index AS ChunkIndex, total_chunks AS TotalChunks FROM entries ORDER BY id",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToList();
        rows.ShouldBe([("h1", 0, 2), ("h2", 1, 2)]);
    }

    // ── WP1: memory_source table + source_id migration (v4→v5) ──

    [RetryFact]
    public async Task EnsureAsync_FromV4_CreatesMemorySourceTable()
    {
        await using var connection = await OpenAsync();
        await SeedV4BankAsync(connection,
            ("h1", "doc.md", "project", "acme", null, "doc.md"),
            ("h2", "doc.md", "project", "acme", null, "doc.md"));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await TableExistsAsync(connection, "memory_source")).ShouldBeTrue(
            "migration from v4 must create the memory_source table");
    }

    [RetryFact]
    public async Task EnsureAsync_FromV4_EntriesHaveSourceId()
    {
        await using var connection = await OpenAsync();
        await SeedV4BankAsync(connection,
            ("h1", "doc.md", "project", "acme", null, "doc.md"),
            ("h2", "doc.md", "project", "acme", null, null));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var columns = await ColumnsAsync(connection, "entries");
        columns.ShouldContain("source_id");

        var sourceIds = (await connection.QueryAsync<long?>(
                new CommandDefinition(
                    "SELECT source_id FROM entries ORDER BY id",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToList();
        sourceIds.ShouldAllBe(id => id.HasValue && id.Value > 0,
            "every entry must have a non-null source_id after migration");
    }

    [RetryFact]
    public async Task EnsureAsync_FreshBank_HasMemorySourceTable()
    {
        await using var connection = await OpenAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await TableExistsAsync(connection, "memory_source")).ShouldBeTrue(
            "a fresh bank must have the memory_source table");
        var columns = await ColumnsAsync(connection, "entries");
        columns.ShouldContain("source_id");
    }

    [RetryFact]
    public async Task EnsureAsync_V5Bank_SkipsMigration()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        // Insert a source and entry to verify they survive a second EnsureAsync untouched.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO memory_source (source_type, source_locator, section)
            VALUES ('file', 'test.md', '## A');
            INSERT INTO entries (hash, path, value, source_file, section, scope, project_id, source_id,
                                 created_at, updated_at, embed_state)
            VALUES ('hx', 'test.md', 'v', 'test.md', '## A', 'project', 'acme', 1, 1, 1, 'pending');
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var sourceCount = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT count(*) FROM memory_source",
                cancellationToken: TestContext.Current.CancellationToken));
        sourceCount.ShouldBe(1, "a v5 bank must not re-run the migration");

        var sourceId = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT source_id FROM entries WHERE hash = 'hx'",
                cancellationToken: TestContext.Current.CancellationToken));
        sourceId.ShouldBe(1, "the existing source_id must survive a second EnsureAsync");
    }

    /// <summary>
    ///     ADR-0018: promotion_queue rows carry the version of the scorer that produced them, so a
    ///     retired scorer's rows can be told apart from current ones. DEFAULT 0 is deliberate — every
    ///     pre-existing row was scored by no versioned scorer at all, so it must read as stale.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV3Bank_AddsScorerVersionColumn_AndExistingRowsDefaultToZero()
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE promotion_queue (
                id          INTEGER PRIMARY KEY,
                project_id  TEXT NOT NULL,
                hash        TEXT NOT NULL,
                path        TEXT NULL,
                value       TEXT NOT NULL,
                source_file TEXT NULL,
                score       REAL NOT NULL,
                reasons     TEXT NOT NULL DEFAULT '[]',
                created_at  INTEGER NOT NULL,
                updated_at  INTEGER NOT NULL,
                UNIQUE (project_id, hash)
            );
            INSERT INTO promotion_queue (project_id, hash, path, value, score, created_at, updated_at)
            VALUES ('acme', 'h1', 'h1.md', 'v1-scored value', 2.5, 1, 1);
            PRAGMA user_version = 3;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var columns = await ColumnsAsync(connection, "promotion_queue");
        columns.ShouldContain("scorer_version");
        var scorerVersion = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT scorer_version FROM promotion_queue WHERE hash = 'h1'",
            cancellationToken: TestContext.Current.CancellationToken));
        scorerVersion.ShouldBe(0, "a pre-migration row was never scored by a versioned scorer, so it must read as stale");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>A bank already stamped at the current version must not re-run the column-add step —
    /// witnessed by an explicit non-default value surviving a second EnsureAsync untouched.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAnAlreadyMigratedBank_DoesNotReMigrate_PromotionQueue()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO promotion_queue (project_id, hash, path, value, score, scorer_version, created_at, updated_at)
            VALUES ('acme', 'h1', 'h1.md', 'v', 1.0, 7, 1, 1)
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var scorerVersion = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT scorer_version FROM promotion_queue WHERE hash = 'h1'",
            cancellationToken: TestContext.Current.CancellationToken));
        scorerVersion.ShouldBe(7, "a bank already at the current version must not be re-migrated");
    }

    // ── WP5b: workspace bucket uniqueness (v6→v7) + promotion_queue.claimed_at (v7→v8) ──

    /// <summary>
    ///     DA-F1 (HIGH): the only case that matters for this ladder step — a real bank that already
    ///     carries workspace-scope duplicates from the gap (the two committed-tier indexes never
    ///     matched a workspace row's <c>scope IS NULL</c>). The step must dedupe first, or index
    ///     creation fails on exactly this bank.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV6Bank_WithExistingWorkspaceDuplicates_DedupesThenCreatesTheIndex()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        // Force the bank back to its pre-fix shape: no workspace index, and duplicate workspace
        // rows already on disk — exactly what a real bank hit by DA-F1 looks like.
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP INDEX uq_entries_workspace_bucket",
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO workspaces (id, project_id, status, created_at) VALUES ('ws-1', 'acme', 'Active', 1)",
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO entries (hash, path, value, workspace_id, created_at, updated_at, embed_state)
            VALUES ('h1', 'note.md', 'workspace content', 'ws-1', 1, 1, 'pending'),
                   ('h1', 'note.md', 'workspace content', 'ws-1', 2, 2, 'pending'),
                   ('h1', 'note.md', 'workspace content', 'ws-1', 3, 3, 'pending');
            """,
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA user_version = 6", cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM entries WHERE hash = 'h1' AND workspace_id = 'ws-1'",
            cancellationToken: TestContext.Current.CancellationToken));
        count.ShouldBe(1L, "the duplicates must be deduped before the index is created");
        var survivorCreatedAt = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT created_at FROM entries WHERE hash = 'h1' AND workspace_id = 'ws-1'",
            cancellationToken: TestContext.Current.CancellationToken));
        survivorCreatedAt.ShouldBe(1L, "the survivor must be the earliest row, same convention as the v1 bucket dedupe");
        (await IndexExistsAsync(connection, "uq_entries_workspace_bucket")).ShouldBeTrue();
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);

        // The index must now actually reject a duplicate insert.
        var ex = await Should.ThrowAsync<SqliteException>(() => connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO entries (hash, path, value, workspace_id, created_at, updated_at, embed_state) " +
            "VALUES ('h1', 'note.md', 'workspace content', 'ws-1', 4, 4, 'pending')",
            cancellationToken: TestContext.Current.CancellationToken)));
        ex.Message.ShouldContain("UNIQUE");
    }

    /// <summary>Different workspaces (or NULL workspace rows) sharing a (path, hash) are not
    /// duplicates and must survive the dedupe untouched.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV6Bank_DedupeOnlyTouchesTrueWorkspaceDuplicates()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP INDEX uq_entries_workspace_bucket",
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO workspaces (id, project_id, status, created_at) VALUES
                ('ws-1', 'acme', 'Active', 1), ('ws-2', 'acme', 'Active', 1);
            INSERT INTO entries (hash, path, value, workspace_id, created_at, updated_at, embed_state)
            VALUES ('h1', 'note.md', 'v', 'ws-1', 1, 1, 'pending'),
                   ('h1', 'note.md', 'v', 'ws-2', 1, 1, 'pending'),
                   ('h2', 'other.md', 'v', 'ws-1', 1, 1, 'pending');
            """,
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA user_version = 6", cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM entries WHERE workspace_id IS NOT NULL",
            cancellationToken: TestContext.Current.CancellationToken));
        count.ShouldBe(3L, "different workspaces (or different hashes) sharing a path are not duplicates");
    }

    [RetryFact]
    public async Task EnsureAsync_FreshBank_HasTheWorkspaceBucketIndex()
    {
        await using var connection = await OpenAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await IndexExistsAsync(connection, "uq_entries_workspace_bucket")).ShouldBeTrue();
    }

    [RetryFact]
    public async Task EnsureAsync_OnAStampedV7Bank_SkipsTheDedupeStep()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP INDEX uq_entries_workspace_bucket",
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await IndexExistsAsync(connection, "uq_entries_workspace_bucket")).ShouldBeFalse(
            "a bank already at the current version must not re-run the v7 step");
    }

    /// <summary>A-F11: promotion_queue.claimed_at backs the claim-by-update pattern; existing rows
    /// must backfill to NULL (unclaimed), never to some non-NULL default that would leave a
    /// perfectly good candidate permanently unclaimable.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV7Bank_AddsClaimedAtColumn_AndExistingRowsDefaultToNull()
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE promotion_queue (
                id          INTEGER PRIMARY KEY,
                project_id  TEXT NOT NULL,
                hash        TEXT NOT NULL,
                path        TEXT NULL,
                value       TEXT NOT NULL,
                source_file TEXT NULL,
                score       REAL NOT NULL,
                reasons     TEXT NOT NULL DEFAULT '[]',
                scorer_version INTEGER NOT NULL DEFAULT 0,
                created_at  INTEGER NOT NULL,
                updated_at  INTEGER NOT NULL,
                UNIQUE (project_id, hash)
            );
            INSERT INTO promotion_queue (project_id, hash, path, value, score, created_at, updated_at)
            VALUES ('acme', 'h1', 'h1.md', 'waiting fact', 2.5, 1, 1);
            PRAGMA user_version = 7;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var columns = await ColumnsAsync(connection, "promotion_queue");
        columns.ShouldContain("claimed_at");
        var claimedAt = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT claimed_at FROM promotion_queue WHERE hash = 'h1'",
            cancellationToken: TestContext.Current.CancellationToken));
        claimedAt.ShouldBeNull("a pre-migration row was never claimed, so it must read as immediately claimable");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    [RetryFact]
    public async Task EnsureAsync_OnAnAlreadyMigratedBank_DoesNotReMigrate_ClaimedAt()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO promotion_queue (project_id, hash, path, value, score, claimed_at, created_at, updated_at)
            VALUES ('acme', 'h1', 'h1.md', 'v', 1.0, 42, 1, 1)
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var claimedAt = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT claimed_at FROM promotion_queue WHERE hash = 'h1'",
            cancellationToken: TestContext.Current.CancellationToken));
        claimedAt.ShouldBe(42L, "a bank already at the current version must not be re-migrated");
    }

    /// <summary>
    ///     H4 migration trap, amended: `CREATE TRIGGER IF NOT EXISTS` never replaces a trigger body
    ///     already on disk, so a body *replacement* cannot ride the same additive mechanism the
    ///     original trigger did. ADR-0023 explicitly rejects a `CurrentVersion` bump for this trigger
    ///     (bumping would make every older binary that already touched a migrated bank refuse to open
    ///     it read-write, per ADR-0019's forward-version guard — costly on a bank shared across
    ///     concurrent sessions). The fix instead stays inside the unconditional `Ddl` script (a
    ///     `DROP TRIGGER IF EXISTS` immediately before an unguarded `CREATE TRIGGER`), which already
    ///     runs in full on every open regardless of stamped version — so this case needs no
    ///     `PRAGMA user_version` manipulation at all, unlike the superseded version of this test.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_WhenTheTriggerIsMissingEntirely_RecreatesItWithTheScopeAwareGuard()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP TRIGGER promotion_queue_entries_ad",
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var sql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'promotion_queue_entries_ad'",
                cancellationToken: TestContext.Current.CancellationToken));
        sql.ShouldNotBeNull();
        sql.ShouldContain("scope");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion,
            "the trigger fix must not require or trigger any version-ladder step");
    }

    /// <summary>
    ///     The case that actually matters: not a missing trigger, but the *old* scope-blind body still
    ///     on disk — exactly what every bank opened by a pre-fix binary carries. No `PRAGMA
    ///     user_version` write here either; the unconditional `Ddl` path must correct this regardless
    ///     of what version the bank is stamped at. Asserting on the SQL text (not just the trigger's
    ///     name existing) is deliberate — a name-only assertion passes against the old body too and
    ///     would let the split ship.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_WhenTheTriggerCarriesTheOldScopeBlindBody_ReplacesItOnReopen()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        // What every bank opened by a pre-fix binary has on disk: the pre-H4 scope-blind body.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TRIGGER promotion_queue_entries_ad;
            CREATE TRIGGER promotion_queue_entries_ad AFTER DELETE ON entries BEGIN
                DELETE FROM promotion_queue
                WHERE project_id = OLD.project_id AND hash = OLD.hash
                  AND NOT EXISTS (SELECT 1 FROM entries e
                                  WHERE e.project_id = OLD.project_id AND e.hash = OLD.hash);
            END;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var sql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'promotion_queue_entries_ad'",
                cancellationToken: TestContext.Current.CancellationToken));
        sql.ShouldNotBeNull();
        // A name-only assertion (the trigger merely exists) would pass against the old
        // scope-blind body too and would let the split ship — the SQL text is the real witness.
        sql.ShouldContain("scope");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion,
            "the trigger fix must not require or trigger any version-ladder step");
    }

    /// <summary>
    ///     The reason the replacement must be conditional, not unconditional: every other statement
    ///     in <c>Ddl</c> is `CREATE ... IF NOT EXISTS`, a no-op read once the object exists. An
    ///     unconditional `DROP TRIGGER` + `CREATE TRIGGER` is a real schema write on every single
    ///     open, and `SqliteConnectionFactory` opens unpooled, per-operation connections —
    ///     `SweepService` opens one per entry. On a large bank that turns one maintenance pass into
    ///     thousands of schema writes, each bumping `PRAGMA schema_version` and forcing every other
    ///     connection's prepared-statement cache to re-prepare, and each opening a window between the
    ///     DROP and the CREATE where the trigger does not exist — a concurrent delete landing in that
    ///     window would produce exactly the orphan ADR-0023 exists to prevent. Once a bank's trigger
    ///     already carries the corrected body, a reopen must therefore cost one indexed
    ///     `sqlite_master` read and no write at all.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnABankAlreadyCarryingTheScopeAwareTrigger_PerformsNoSchemaWriteOnReopen()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var before = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("PRAGMA schema_version", cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var after = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("PRAGMA schema_version", cancellationToken: TestContext.Current.CancellationToken));
        after.ShouldBe(before,
            "a bank whose trigger already carries the scope-aware guard must not take a schema write on reopen");
    }

    // ── WP0: metrics table + indexes (docs/plans/2026-08-15-performance-metrics-implementation.md) ──

    [RetryFact]
    public async Task EnsureAsync_FreshBank_HasMetricsTableAndAllThreeIndexes()
    {
        await using var connection = await OpenAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await TableExistsAsync(connection, "metrics")).ShouldBeTrue("a fresh bank must have the metrics table");
        (await IndexExistsAsync(connection, "idx_metrics_name_time")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_metrics_project_time")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_metrics_recorded_at")).ShouldBeTrue(
            "review-fixes finding 4: the retention reaper deletes on recorded_at alone");
    }

    /// <summary>
    ///     The criterion finding B exists for (docs/plans/2026-08-15-performance-metrics-implementation.md,
    ///     WP0): a bank already stamped at CurrentVersion — the state every existing developer bank is
    ///     in before this build's first open — must still gain the table and every index on reopen,
    ///     because they live in the unconditional Ddl string, not the fresh-only branch. Dropping the
    ///     table also drops its indexes, so this simulates "predates the metrics feature entirely".
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnALegacyBankStampedAtCurrentVersion_WithMetricsTableAbsent_CreatesTheTableAndAllThreeIndexes()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP TABLE metrics", cancellationToken: TestContext.Current.CancellationToken));
        // ADR-0075: a real bank that predates this feature also predates the Ddl digest gate and
        // reads application_id = 0, so the drop alone does not represent "legacy" once Ddl is
        // gated — the digest must say so too, or the gate (correctly) skips Ddl and finds nothing to fix.
        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA application_id = 0", cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await TableExistsAsync(connection, "metrics")).ShouldBeTrue(
            "the metrics table lives in the unconditional Ddl string, so it must reach a legacy bank on reopen");
        (await IndexExistsAsync(connection, "idx_metrics_name_time")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_metrics_project_time")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_metrics_recorded_at")).ShouldBeTrue(
            "review-fixes finding 4: a legacy bank must gain the recorded_at index too, on reopen, not only a fresh bank");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion,
            "no ladder step is needed or expected for the metrics table");
    }

    /// <summary>
    ///     The mirror case to the one above: a bank that already has the metrics table (and its two
    ///     original indexes) from before this fix, but predates idx_metrics_recorded_at, must gain it
    ///     on reopen too — `CREATE INDEX IF NOT EXISTS` in the unconditional Ddl string reaches an
    ///     existing table exactly the way it reaches an existing bank missing the table entirely.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnABankWithTheMetricsTable_ButMissingTheRecordedAtIndex_AddsItOnReopen()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP INDEX idx_metrics_recorded_at", cancellationToken: TestContext.Current.CancellationToken));
        // ADR-0075: see the sibling test above — the digest, not just the object, must reflect
        // the pre-fix state or the gate correctly skips Ddl and never notices the dropped index.
        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA application_id = 0", cancellationToken: TestContext.Current.CancellationToken));
        (await IndexExistsAsync(connection, "idx_metrics_recorded_at")).ShouldBeFalse("simulates a bank from before this fix");

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await IndexExistsAsync(connection, "idx_metrics_recorded_at")).ShouldBeTrue();
    }

    // ── ADR-0156: the log sink (schema v25) ──

    /// <summary>
    ///     ADR-0156 (b)/(c)/(e): a fresh bank carries the live log, the roll-up and the settings
    ///     snapshot beside <c>metrics</c>, each with the index its own query path needs. And
    ///     <c>metrics.trace_id</c> — the single key that joins a failure to the measurement of the
    ///     call that produced it — is the table's LAST column, because <c>ALTER TABLE ADD COLUMN</c>
    ///     appends: any other position makes a migrated bank carry its columns in a different order
    ///     than a fresh one, and the doctor compares columns by name only.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAFreshBank_CreatesTheLogTablesAndTheMetricsTraceId()
    {
        await using var connection = await OpenAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await ReadVersionAsync(connection)).ShouldBe(25L, "the log sink is schema v25");

        foreach (var table in new[] { "log_entries", "log_aggregates", "log_settings_snapshots" })
        {
            (await TableExistsAsync(connection, table)).ShouldBeTrue($"a fresh bank must carry the {table} table");
        }

        (await IndexExistsAsync(connection, "idx_log_entries_recorded_at")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_log_entries_trace_id")).ShouldBeTrue(
            "the correlation key is only a join key if it is indexed");
        (await IndexExistsAsync(connection, "idx_log_entries_level_time")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_log_aggregates_bucket")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_metrics_trace_id")).ShouldBeTrue(
            "logs dump joins metrics on trace_id: without this index the join full-scans the whole metrics table");

        (await ColumnsAsync(connection, "metrics")).Last().ShouldBe("trace_id",
            "ALTER TABLE ADD COLUMN appends, so the Ddl must declare trace_id last or a migrated bank differs from a fresh one");
    }

    /// <summary>
    ///     ADR-0156: the unconditional <c>Ddl</c> block implements v25 twice — for a fresh bank, and
    ///     for a bank the ladder rung repairs — so the two must produce the SAME shape. Compared by
    ///     stored SQL text and object inventory, never by <c>pragma_table_info</c> alone: a column
    ///     tuple comparison cannot see the <c>level</c> CHECK or <c>log_aggregates</c>' UNIQUE
    ///     constraint, so a rung without them stays green until the roll-up's ON CONFLICT throws at
    ///     runtime.
    ///     <para>
    ///         The fixture's digest is stamped at the CURRENT value on purpose: the Ddl block creates
    ///         the three tables unconditionally, so a stale digest would create them and leave the
    ///         rung untested. Only <c>user_version = 24</c> plus a current digest routes the repair
    ///         through <see cref="MemorySchema" />' ladder alone.
    ///     </para>
    /// </summary>
    [RetryFact]
    public async Task MigrateToV25_ProducesTheSameShapeAsAFreshBank()
    {
        await using var fresh = await OpenAsync();
        await MemorySchema.EnsureAsync(fresh, TestContext.Current.CancellationToken);

        await using var migrated = await OpenAsync();
        await MemorySchema.EnsureAsync(migrated, TestContext.Current.CancellationToken);
        await StripV25AdditionsAsync(migrated);

        await MemorySchema.EnsureAsync(migrated, TestContext.Current.CancellationToken);

        (await ReadVersionAsync(migrated)).ShouldBe(25L, "the v25 rung stamps the version it implements");

        foreach (var table in new[] { "log_entries", "log_aggregates", "log_settings_snapshots" })
        {
            (await TableSqlAsync(migrated, table)).ShouldBe(await TableSqlAsync(fresh, table),
                $"{table} must be created by the rung with exactly the text the Ddl executes");
        }

        (await NamedObjectsAsync(migrated)).ShouldBe(await NamedObjectsAsync(fresh),
            "the rung must leave the same tables, indexes and triggers the Ddl leaves");
        (await IndexExistsAsync(migrated, "idx_metrics_trace_id")).ShouldBeTrue(
            "a migrated bank's dump joins on trace_id too, so the rung must create the join index");
        (await AutoIndexesAsync(migrated)).ShouldBe(await AutoIndexesAsync(fresh),
            "log_aggregates' UNIQUE and log_settings_snapshots' UNIQUE hash are table constraints, so they are sqlite_autoindex_* objects");

        // Not the stored SQL: ALTER TABLE appends the column to the text too, so the two banks'
        // metrics SQL differs by construction. The column ORDER is the thing the Ddl controls.
        (await ColumnsAsync(migrated, "metrics")).ShouldBe(await ColumnsAsync(fresh, "metrics"),
            "a migrated bank must carry metrics' columns in the same order as a fresh one");
    }

    /// <summary>Strips the v25 additions and stamps v24: the bank a 2.10.x binary leaves behind.</summary>
    private static async Task StripV25AdditionsAsync(SqliteConnection connection)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "DROP TABLE IF EXISTS log_entries; DROP TABLE IF EXISTS log_aggregates; DROP TABLE IF EXISTS log_settings_snapshots;",
            cancellationToken: TestContext.Current.CancellationToken));
        if ((await ColumnsAsync(connection, "metrics")).Contains("trace_id"))
        {
            // The join index goes with the column it covers: SQLite refuses to drop a column an
            // index still names, and a pre-v25 bank carries neither.
            await connection.ExecuteAsync(new CommandDefinition(
                "DROP INDEX IF EXISTS idx_metrics_trace_id", cancellationToken: TestContext.Current.CancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                "ALTER TABLE metrics DROP COLUMN trace_id", cancellationToken: TestContext.Current.CancellationToken));
        }

        await connection.ExecuteAsync(new CommandDefinition(
            $"PRAGMA user_version = 24; PRAGMA application_id = {MemorySchema.SchemaDigest}",
            cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>Builds a v1-shaped bank (stamped user_version = 1) with vec_entries at the given dimension and the given rows.</summary>
    private static async Task SeedV1BankAsync(SqliteConnection connection,
        params (string Hash, string Path, string? Scope, string ProjectId, string? ContextLabel, string? WorkspaceId, string? SourceFile, bool Embedded)[] rows) =>
        await SeedV1BankAsync(connection, dimension: 384, rows);

    private static async Task SeedV1BankAsync(SqliteConnection connection, int dimension,
        params (string Hash, string Path, string? Scope, string ProjectId, string? ContextLabel, string? WorkspaceId, string? SourceFile, bool Embedded)[] rows)
    {
        await connection.ExecuteAsync(new CommandDefinition(V1Ddl, cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            $"CREATE VIRTUAL TABLE vec_entries USING vec0(embedding float[{dimension}])",
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            $"CREATE VIRTUAL TABLE vec_structure USING vec0(embedding float[{dimension}])",
            cancellationToken: TestContext.Current.CancellationToken));

        var workspaceIds = rows.Select(r => r.WorkspaceId).Where(id => id is not null).Distinct().ToList();
        foreach (var workspaceId in workspaceIds)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO workspaces (id, project_id, status, created_at) VALUES (@id, 'acme', 'Active', 1)",
                new { id = workspaceId }, cancellationToken: TestContext.Current.CancellationToken));
        }

        foreach (var row in rows)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO entries (hash, path, value, source_file, scope, project_id, context_label, workspace_id,
                                      created_at, updated_at, embed_state, embedding)
                VALUES (@hash, @path, 'seeded', @sourceFile, @scope, @projectId, @contextLabel, @workspaceId,
                        1, 1, @embedState, @embedding)
                """,
                new
                {
                    hash = row.Hash,
                    path = row.Path,
                    sourceFile = row.SourceFile,
                    scope = row.Scope,
                    projectId = row.ProjectId,
                    contextLabel = row.ContextLabel,
                    workspaceId = row.WorkspaceId,
                    embedState = row.Embedded ? "embedded" : "pending",
                    embedding = row.Embedded ? EmbeddingBlob.ToBytes(new float[dimension]) : null
                },
                cancellationToken: TestContext.Current.CancellationToken));
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA user_version = 1", cancellationToken: TestContext.Current.CancellationToken));
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        // The DDL declares vec0 virtual tables, so the module has to be loaded exactly as
        // SqliteConnectionFactory.InitializeAsync does before the schema can be applied.
        connection.EnableExtensions();
        connection.LoadVector();
        return connection;
    }

    private static async Task<long> ReadVersionAsync(SqliteConnection connection) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "PRAGMA user_version", cancellationToken: TestContext.Current.CancellationToken));

    private static async Task<IReadOnlyCollection<string>> ColumnsAsync(SqliteConnection connection, string table) =>
    [
        .. await connection.QueryAsync<string>(new CommandDefinition(
            $"SELECT name FROM pragma_table_info('{table}')",
            cancellationToken: TestContext.Current.CancellationToken))
    ];

    private static async Task<bool> IndexExistsAsync(SqliteConnection connection, string name) =>
        await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = @name",
            new { name }, cancellationToken: TestContext.Current.CancellationToken)) is not null;

    private static async Task<bool> SettingExistsAsync(SqliteConnection connection, string key) =>
        await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT 1 FROM settings WHERE key = @key",
            new { key }, cancellationToken: TestContext.Current.CancellationToken)) is not null;

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string name) =>
        await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name",
            new { name }, cancellationToken: TestContext.Current.CancellationToken)) is not null;

    private static async Task<string?> TableSqlAsync(SqliteConnection connection, string name) =>
        await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = @name",
            new { name }, cancellationToken: TestContext.Current.CancellationToken));

    /// <summary>Every non-sqlite_ table/index/trigger, as "type:name" — the shape inventory both banks are diffed against.</summary>
    private static async Task<IReadOnlyCollection<string>> NamedObjectsAsync(SqliteConnection connection) =>
    [
        .. await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT type || ':' || name FROM sqlite_master
            WHERE type IN ('table','index','trigger') AND name NOT LIKE 'sqlite_%'
            ORDER BY type, name
            """, cancellationToken: TestContext.Current.CancellationToken))
    ];

    private static async Task<IReadOnlyCollection<string>> AutoIndexesAsync(SqliteConnection connection) =>
    [
        .. await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'sqlite_autoindex_%' ORDER BY name",
            cancellationToken: TestContext.Current.CancellationToken))
    ];

    /// <summary>Builds a v4-shaped bank (stamped user_version = 4) with the given entries.
    /// The schema has no memory_source table and no source_id column on entries — exactly
    /// what a bank opened by a pre-v5 binary looks like.</summary>
    private static async Task SeedV4BankAsync(SqliteConnection connection,
        params (string Hash, string Path, string Scope, string ProjectId, string? WorkspaceId, string? SourceFile)[] rows)
    {
        // v4 schema: everything through MigrateToV4Async, but no memory_source / source_id.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE workspaces (
                id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                closed_at INTEGER NULL
            );

            CREATE TABLE entries (
                id INTEGER PRIMARY KEY,
                hash TEXT,
                path TEXT,
                value TEXT,
                source_file TEXT,
                section TEXT,
                scope TEXT CHECK(scope IN ('shared','project','custom')) NULL,
                project_id TEXT NULL,
                context_label TEXT NULL,
                workspace_id TEXT NULL,
                agent_id TEXT NULL,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL,
                access_count INTEGER NOT NULL DEFAULT 0,
                last_accessed_at INTEGER NULL,
                rating REAL NOT NULL DEFAULT 0.5,
                ttl_days INTEGER NULL,
                embed_state TEXT NOT NULL DEFAULT 'pending' CHECK(embed_state IN ('pending','embedded')),
                embedding BLOB NULL,
                heading_path TEXT NULL,
                structure_embedding BLOB NULL,
                chunk_index INTEGER NOT NULL DEFAULT 0,
                total_chunks INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (workspace_id) REFERENCES workspaces(id) ON DELETE RESTRICT,
                CHECK ((workspace_id IS NULL AND scope IN ('shared','project','custom')) OR (workspace_id IS NOT NULL AND scope IS NULL))
            );

            CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);

            CREATE VIRTUAL TABLE entries_fts USING fts5(
                value, source_file, section, content='entries', content_rowid='id'
            );

            CREATE TRIGGER entries_fts_ai AFTER INSERT ON entries BEGIN
                INSERT INTO entries_fts(rowid, value, source_file, section)
                VALUES (new.id, new.value, new.source_file, new.section);
            END;

            CREATE TABLE IF NOT EXISTS promotion_queue (
                id INTEGER PRIMARY KEY,
                project_id TEXT NOT NULL,
                hash TEXT NOT NULL,
                path TEXT NULL,
                value TEXT NOT NULL,
                source_file TEXT NULL,
                score REAL NOT NULL,
                reasons TEXT NOT NULL DEFAULT '[]',
                scorer_version INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL,
                UNIQUE (project_id, hash)
            );

            CREATE UNIQUE INDEX uq_entries_shared_bucket
                ON entries(path, hash) WHERE scope = 'shared';
            CREATE UNIQUE INDEX uq_entries_committed_bucket
                ON entries(path, hash, project_id, scope, COALESCE(context_label, ''))
                WHERE scope IN ('project', 'custom');
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        foreach (var row in rows)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO entries (hash, path, value, source_file, scope, project_id, workspace_id,
                                      created_at, updated_at, embed_state)
                VALUES (@hash, @path, 'seeded', @sourceFile, @scope, @projectId, @workspaceId, 1, 1, 'pending')
                """,
                new
                {
                    hash = row.Hash,
                    path = row.Path,
                    sourceFile = row.SourceFile,
                    scope = row.Scope,
                    projectId = row.ProjectId,
                    workspaceId = row.WorkspaceId
                },
                cancellationToken: TestContext.Current.CancellationToken));
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "PRAGMA user_version = 4", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Unconditional no-overlapping-watches prune (orchestrator ruling, S7 — no longer a v11
    ///     ladder step): per-project outermost-watch prune, the same algorithm the runtime add-time
    ///     rule uses (WatchOverlapResolverTests), reused here rather than reimplemented
    ///     (WatchOverlapResolver). Proven against a bank ALREADY stamped at CurrentVersion — the
    ///     ladder-gated shape this superseded would have skipped it entirely at that point.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_BankWithNestedWatches_PrunesTheNarrower_ReturnsThePrunedList()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo', 1, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo/src', 2, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo2', 3, 0);
            INSERT INTO watch_files (project_id, path, file_hash, updated_at)
                VALUES ('acme', '/repo/src/a.md', 'h1', 1);
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        var result = await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        result.Pruned.ShouldHaveSingleItem();
        result.Pruned[0].Path.ShouldBe("/repo/src");
        result.Pruned[0].CoveredBy.ShouldBe("/repo");
        result.Warnings.ShouldBeEmpty();
        var remaining = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT path FROM watches WHERE project_id = 'acme' ORDER BY path",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ToArray();
        remaining.ShouldBe(["/repo", "/repo2"]);
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM watch_files WHERE project_id = 'acme'",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L, "the pruned watch's fingerprints cascade with it");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    [RetryFact]
    public async Task EnsureAsync_BankWithNoOverlap_MigratesCleanly_EmptyPrunedList()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo-a', 1, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo-b', 2, 0);
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        var result = await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        result.Pruned.ShouldBeEmpty();
        result.Warnings.ShouldBeEmpty();
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     S8 hardening: a single malformed watch row (a blank path <see cref="AiRaccoon.Core.Ingestion.IngestPath.ResolveReal" />
    ///     cannot resolve) must never fail the whole bank open. That project is skipped (its rows
    ///     stay untouched, no crash) and reported as a warning; every OTHER project, including a
    ///     genuinely overlapping one, still resolves and prunes normally.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OneProjectHasAMalformedWatchRow_SkipsThatProject_StillOpensAndPrunesOthers()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('broken', '', 1, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('broken', '/also-broken-group', 2, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('healthy', '/repo', 1, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('healthy', '/repo/src', 2, 0);
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        // A throw here (rather than a graceful skip-and-warn) IS the test failure — no
        // Should.NotThrowAsync wrapper needed, an uncaught exception fails the test either way.
        var result = await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        result.Pruned.ShouldHaveSingleItem("the healthy project must still resolve and prune normally");
        result.Pruned[0].Path.ShouldBe("/repo/src");
        result.Warnings.ShouldHaveSingleItem();
        result.Warnings[0].ProjectId.ShouldBe("broken");

        var brokenCount = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM watches WHERE project_id = 'broken'",
            cancellationToken: TestContext.Current.CancellationToken));
        brokenCount.ShouldBe(2L, "the malformed project's rows must be left completely untouched, not pruned");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>Reopen-is-a-no-op: once the bank has no overlaps left, a second open prunes and warns nothing.</summary>
    [RetryFact]
    public async Task EnsureAsync_ReopenAfterAPriorPrune_PrunesNothing_WarnsNothing()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo', 1, 0);
            INSERT INTO watches (project_id, path, created_at, last_change_ts) VALUES ('acme', '/repo/src', 2, 0);
            """,
            cancellationToken: TestContext.Current.CancellationToken));
        var first = await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        first.Pruned.ShouldHaveSingleItem();

        var second = await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        second.Pruned.ShouldBeEmpty();
        second.Warnings.ShouldBeEmpty();
    }

    // ── v11: sync_tombstones project_id shape migration ──

    /// <summary>
    ///     The exact repro from the live bank: a legacy <c>sync_tombstones</c> table whose
    ///     <c>project_id</c> is <c>TEXT</c> (nullable, not PK) instead of <c>TEXT NOT NULL</c> as
    ///     part of a composite primary key. The v11 ladder step must detect the mismatch, recreate
    ///     the table with the correct shape, and preserve existing data.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV10Bank_WithLegacySyncTombstones_RecreatesWithCorrectShape_AndPreservesData()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        // Simulate the legacy shape: drop the correct table and recreate with project_id as
        // plain TEXT (no NOT NULL, no PK) — exactly what an ALTER TABLE ADD COLUMN produces.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE sync_tombstones;
            CREATE TABLE sync_tombstones (
                project_id TEXT,
                hash TEXT NOT NULL,
                scope TEXT NOT NULL,
                deleted_at INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX uq_sync_tombstones_project_identity
                ON sync_tombstones(project_id, hash, scope);
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES ('acme', 'h1', 'project', 100);
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES ('acme', 'h2', 'shared', 200);
            PRAGMA user_version = 10;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        // Verify the label-aware identity the ladder now ends at: v11 rebuilt the composite-PK
        // shape and v15 then rebuilt that into (project_id, hash, scope, COALESCE(context_label,'')).
        var columns = await connection.QueryAsync<ColumnRow>(
            new CommandDefinition(
                "SELECT name, type, \"notnull\", pk FROM pragma_table_info('sync_tombstones')",
                cancellationToken: TestContext.Current.CancellationToken));
        var projectIdCol = columns.First(c => c.Name == "project_id");
        projectIdCol.Type.ShouldBe("TEXT");
        projectIdCol.NotNull.ShouldBe(1L);
        columns.ShouldContain(c => c.Name == "context_label" && c.NotNull == 0L,
            "v15 rebuilds the v11 table into the label-aware shape");
        (await IndexExistsAsync(connection, "uq_sync_tombstones_identity")).ShouldBeTrue(
            "the COALESCE-based unique index is the tombstone identity now — there is no PK");

        // Verify data was preserved.
        var rows = (await connection.QueryAsync<(string ProjectId, string Hash, string Scope, long DeletedAt)>(
                new CommandDefinition(
                    "SELECT project_id AS ProjectId, hash AS Hash, scope AS Scope, deleted_at AS DeletedAt FROM sync_tombstones ORDER BY hash",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToList();
        rows.ShouldBe([
            ("acme", "h1", "project", 100),
            ("acme", "h2", "shared", 200)
        ]);
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     A bank whose table already carries the v11-era composite shape must not be rebuilt by
    ///     the v11 step. Witnessed by the ''-project_id row: only the skip path preserves it (a
    ///     rebuild's copy filter drops unscoped rows). v15 still rebuilds the table afterward —
    ///     the label-aware identity cannot be reached by ALTERing the old PRIMARY KEY away.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV10Bank_WithCorrectSyncTombstones_SkipsTheMigration()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE sync_tombstones;
            CREATE TABLE sync_tombstones (
                project_id TEXT NOT NULL,
                hash TEXT NOT NULL,
                scope TEXT NOT NULL,
                deleted_at INTEGER NOT NULL,
                PRIMARY KEY (project_id, hash, scope)
            );
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES ('acme', 'h1', 'project', 100);
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES ('', 'h-unscoped', 'project', 100);
            PRAGMA user_version = 10;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var count = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT count(*) FROM sync_tombstones",
                cancellationToken: TestContext.Current.CancellationToken));
        count.ShouldBe(2L,
            "the v11 step must skip the correct shape — a rebuild's copy filter drops the ''-project_id row");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     The full-shape gate, witnessed inverted to the skip case: a table whose project_id is
    ///     NOT NULL + PK but whose hash/scope are not composite-key members must still be rebuilt,
    ///     so the rebuild's copy filter DROPS its ''-project_id row — its absence is the proof the
    ///     v11 step rebuilt instead of skipping.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV10Bank_WithAPartiallyCorrectShape_StillRecreates()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        // project_id looks right (NOT NULL, pk=1) but the PK does not include hash/scope.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE sync_tombstones;
            CREATE TABLE sync_tombstones (
                project_id TEXT NOT NULL PRIMARY KEY,
                hash TEXT NOT NULL,
                scope TEXT NOT NULL,
                deleted_at INTEGER NOT NULL
            );
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES ('acme', 'h1', 'project', 100);
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES ('', 'h-unscoped', 'project', 100);
            PRAGMA user_version = 10;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM sync_tombstones WHERE hash = 'h-unscoped'",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L, "the ''-project_id row is dropped only by a rebuild — the full-shape gate rejected the partial shape");
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM sync_tombstones WHERE hash = 'h1'",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(1L, "the well-keyed row survives the rebuild");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     The copy is total: a legacy row whose project_id holds an INTEGER value (pre-affinity
    ///     write) must survive as its text form — a dynamic cast would throw here and strand a
    ///     bank that can never reach v11.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV10Bank_WithNonTextProjectIdValues_CopiesThemAsText()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE sync_tombstones;
            CREATE TABLE sync_tombstones (
                project_id,
                hash TEXT NOT NULL,
                scope TEXT NOT NULL,
                deleted_at INTEGER NOT NULL
            );
            INSERT INTO sync_tombstones (project_id, hash, scope, deleted_at)
                VALUES (42, 'h1', 'project', 100);
            PRAGMA user_version = 10;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var rows = (await connection.QueryAsync<(string ProjectId, string Hash)>(
                new CommandDefinition(
                    "SELECT project_id AS ProjectId, hash AS Hash FROM sync_tombstones",
                    cancellationToken: TestContext.Current.CancellationToken)))
            .ToList();
        rows.ShouldHaveSingleItem("the integer-keyed row must survive the copy");
        rows[0].ProjectId.ShouldBe("42", "an INTEGER project_id is copied through CAST AS TEXT, not thrown on");
        rows[0].Hash.ShouldBe("h1");
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     A pre-ALTER legacy table has NO project_id column at all — the copy SELECT would
    ///     throw 'no such column' and strand the bank. Nothing meaningful survives (every row
    ///     would be unscoped), so the step must recreate empty and still stamp v11.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV10Bank_WithNoProjectIdColumn_RecreatesEmpty_AndStampsV11()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE sync_tombstones;
            CREATE TABLE sync_tombstones (
                hash TEXT NOT NULL,
                scope TEXT NOT NULL,
                deleted_at INTEGER NOT NULL
            );
            INSERT INTO sync_tombstones (hash, scope, deleted_at)
                VALUES ('h1', 'project', 100);
            PRAGMA user_version = 10;
            """,
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        // The bank must have advanced past v11's gate: a fresh EnsureAsync must not re-enter
        // the ladder for this table, and the table must carry the label-aware shape.
        var columns = await connection.QueryAsync<ColumnRow>(
            new CommandDefinition(
                "SELECT name, type, \"notnull\", pk FROM pragma_table_info('sync_tombstones')",
                cancellationToken: TestContext.Current.CancellationToken));
        columns.ShouldContain(c => c.Name == "project_id" && c.NotNull == 1L,
            "the rebuild adds project_id NOT NULL — the label-aware shape carries no PK");
        columns.ShouldContain(c => c.Name == "context_label" && c.NotNull == 0L);
        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);

        // A second open must be a clean no-op (the regression the CI run caught).
        await Should.NotThrowAsync(() => MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken));
    }

    // ── v17: entries workspace-XOR-scope CHECK closes the NEITHER gap (F34) ──

    /// <summary>Gate (a): a row with neither a scope nor a workspace_id must be rejected outright —
    /// before the fix, SQLite passed a CHECK that evaluated to NULL for exactly this shape.</summary>
    [RetryFact]
    public async Task EnsureAsync_FreshBank_RejectsAnEntryWithNeitherScopeNorWorkspace()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<SqliteException>(() => connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO entries (hash, path, value, scope, project_id, workspace_id, created_at, updated_at)
            VALUES ('h-neither', 'p.md', 'v', NULL, 'acme', NULL, 1, 1)
            """,
            cancellationToken: TestContext.Current.CancellationToken)));
        ex.Message.ShouldContain("CHECK");
    }

    /// <summary>Gate (d), regression control: the both-set case must still fail — the fix only
    /// closes the NEITHER gap, it must not loosen the pre-existing BOTH guard.</summary>
    [RetryFact]
    public async Task EnsureAsync_FreshBank_StillRejectsAnEntryWithBothScopeAndWorkspace()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO workspaces (id, project_id, status, created_at) VALUES ('ws-both', 'acme', 'Active', 1)",
            cancellationToken: TestContext.Current.CancellationToken));

        var ex = await Should.ThrowAsync<SqliteException>(() => connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO entries (hash, path, value, scope, project_id, workspace_id, created_at, updated_at)
            VALUES ('h-both', 'p.md', 'v', 'project', 'acme', 'ws-both', 1, 1)
            """,
            cancellationToken: TestContext.Current.CancellationToken)));
        ex.Message.ShouldContain("CHECK");
    }

    /// <summary>
    ///     Gate (b): a v16 bank carrying one pre-F34 NULL/NULL row alongside a normal row from every
    ///     tier must migrate to v17 with the NULL/NULL row (and its FTS/vec companion rows) gone,
    ///     every other row surviving with its original rowid (FTS/vec0 key on it), FTS still finding
    ///     the survivors, and every entries-bound trigger still firing afterward. Positive control: a
    ///     delete after the migration still writes its tombstone — ruling out "the rebuild quietly
    ///     broke sync_tombstones too" passing this gate by accident.
    /// </summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV16Bank_WithANeitherRow_RemovesIt_PreservesEveryOtherRowsRowid_AndKeepsFtsAndTriggersWorking()
    {
        await using var connection = await OpenV16BankAsync();
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO workspaces (id, project_id, status, created_at) VALUES ('ws-1', 'acme', 'Active', 1)",
            cancellationToken: TestContext.Current.CancellationToken));

        var neitherId = await InsertEntryAsync(connection, "h-neither", "neither.md", scope: null, projectId: "acme", workspaceId: null);
        // Give the doomed row FTS + vec/structure companion rows too, so their removal is proven,
        // not merely assumed because the parent row disappeared (the AFTER UPDATE OF embed_state /
        // structure_embedding triggers, not the INSERT, are what actually populate vec0).
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE entries SET embed_state = 'embedded', embedding = @blob, structure_embedding = @blob WHERE id = @id",
            new { id = neitherId, blob = EmbeddingBlob.ToBytes(new float[384]) },
            cancellationToken: TestContext.Current.CancellationToken));

        var sharedId = await InsertEntryAsync(connection, "h-shared", "shared.md", scope: "shared", projectId: "acme", workspaceId: null);
        var projectRowId = await InsertEntryAsync(connection, "h-project", "project.md", scope: "project", projectId: "acme", workspaceId: null);
        var customId = await InsertEntryAsync(connection, "h-custom", "custom.md", scope: "custom", projectId: "acme", workspaceId: null);
        var workspaceRowId = await InsertEntryAsync(connection, "h-workspace", "workspace.md", scope: null, projectId: "acme", workspaceId: "ws-1");

        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM entries_fts", cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(5L, "every seeded row, including the doomed one, must be indexed before the migration runs");
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM vec_entries", cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(1L, "only the doomed row was marked embedded");
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM vec_structure", cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(1L, "only the doomed row carries a structure vector");

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);

        // The NEITHER row, and every one of its companion rows, is gone.
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM entries WHERE hash = 'h-neither'",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L);
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM entries_fts WHERE rowid = @id", new { id = neitherId },
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L, "the doomed row's FTS companion row must go with it");
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM vec_entries WHERE rowid = @id", new { id = neitherId },
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L, "the doomed row's vec_entries companion row must go with it");
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM vec_structure WHERE rowid = @id", new { id = neitherId },
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L, "the doomed row's vec_structure companion row must go with it");

        // Every other row survives with its exact original rowid.
        var survivors = (await connection.QueryAsync<(string Hash, long Id)>(new CommandDefinition(
                "SELECT hash AS Hash, id AS Id FROM entries",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ToDictionary(r => r.Hash, r => r.Id, StringComparer.Ordinal);
        survivors.Count.ShouldBe(4);
        survivors["h-shared"].ShouldBe(sharedId);
        survivors["h-project"].ShouldBe(projectRowId);
        survivors["h-custom"].ShouldBe(customId);
        survivors["h-workspace"].ShouldBe(workspaceRowId);

        // FTS still finds every survivor by its rowid — proves the rebuild's copy kept ids intact
        // and the pre-existing FTS shadow data still resolves against them.
        foreach (var id in survivors.Values)
        {
            (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT count(*) FROM entries_fts WHERE rowid = @id", new { id },
                    cancellationToken: TestContext.Current.CancellationToken)))
                .ShouldBe(1L, $"survivor row {id} must still resolve through entries_fts");
        }

        // Every entries-bound derived object the rebuild had to recreate is back.
        (await IndexExistsAsync(connection, "uq_entries_shared_bucket")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "uq_entries_committed_bucket")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "uq_entries_workspace_bucket")).ShouldBeTrue();
        (await IndexExistsAsync(connection, "idx_entries_source_id")).ShouldBeTrue();

        // Triggers still fire after the rebuild: a fresh insert is indexed by entries_fts_ai...
        var freshId = await InsertEntryAsync(connection, "h-fresh", "fresh.md", scope: "project", projectId: "acme", workspaceId: null);
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM entries_fts WHERE rowid = @id", new { id = freshId },
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(1L, "entries_fts_ai must still fire on a post-migration insert");

        // ...and a delete removes it again via entries_fts_ad.
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM entries WHERE id = @id", new { id = freshId },
            cancellationToken: TestContext.Current.CancellationToken));
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM entries_fts WHERE rowid = @id", new { id = freshId },
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L, "entries_fts_ad must still fire on a post-migration delete");

        // Positive control: a real delete-then-tombstone (MemorySql.TombstoneFromPredicate, the
        // production write path) must still succeed after the rebuild — proves sync_tombstones and
        // its identity index survived untouched, not merely that entries itself still works.
        await connection.ExecuteAsync(new CommandDefinition(
            MemorySql.TombstoneFromPredicate("hash = @hash AND project_id = @projectId"),
            new { hash = "h-shared", projectId = "acme", deletedAt = 999L },
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM entries WHERE hash = 'h-shared'",
            cancellationToken: TestContext.Current.CancellationToken));

        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM sync_tombstones WHERE hash = 'h-shared' AND deleted_at = 999",
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(1L, "a delete after the migration must still write its tombstone");
    }

    [RetryFact]
    public async Task EnsureAsync_FreshBank_EntriesCarryEmbedAttemptsDefaultingToZero()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var id = await InsertEntryAsync(connection, "h-1", "a.md", scope: "project", projectId: "acme", workspaceId: null);

        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT embed_attempts FROM entries WHERE id = @id", new { id },
                cancellationToken: TestContext.Current.CancellationToken)))
            .ShouldBe(0L);
    }

    /// <summary>A bank written by a build before the attempts column gains it on its next open.</summary>
    [RetryFact]
    public async Task EnsureAsync_CurrentVersionBankWithAStaleDigest_AddsEntriesEmbedAttempts()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"ALTER TABLE entries DROP COLUMN embed_attempts; PRAGMA application_id = {MemorySchema.SchemaDigest + 1};",
            cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await ColumnsAsync(connection, "entries")).ShouldContain("embed_attempts");
    }

    /// <summary>The v17 step rebuilds entries from a fixed column list, so the column must survive it.</summary>
    [RetryFact]
    public async Task EnsureAsync_OnAV16Bank_EntriesStillCarryEmbedAttemptsAfterTheRebuild()
    {
        await using var connection = await OpenV16BankAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        (await ReadVersionAsync(connection)).ShouldBe(MemorySchema.CurrentVersion);
        (await ColumnsAsync(connection, "entries")).ShouldContain("embed_attempts");
    }

    /// <summary>
    ///     Builds a v16-shaped bank: a full, current-shape bank (every trigger, index and companion
    ///     table created exactly as production does, via a real <see cref="MemorySchema.EnsureAsync" />
    ///     on a fresh file), with the entries table's pre-F34 CHECK patched back in via a direct
    ///     <c>sqlite_master</c> edit — the only thing F34 changed — and stamped at user_version 16.
    ///     Faithful to a real bank without hand-duplicating fifteen-plus DDL statements a second time.
    /// </summary>
    private static async Task<SqliteConnection> OpenV16BankAsync()
    {
        var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            PRAGMA writable_schema = ON;
            UPDATE sqlite_master
               SET sql = replace(sql, 'scope IS NOT NULL AND scope IN', 'scope IN')
             WHERE type = 'table' AND name = 'entries';
            PRAGMA writable_schema = RESET;
            PRAGMA user_version = 16;
            """,
            cancellationToken: TestContext.Current.CancellationToken));
        return connection;
    }

    private static async Task<long> InsertEntryAsync(SqliteConnection connection, string hash, string path,
        string? scope, string projectId, string? workspaceId)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO entries (hash, path, value, scope, project_id, workspace_id, created_at, updated_at, embed_state)
            VALUES (@hash, @path, 'seeded', @scope, @projectId, @workspaceId, 1, 1, 'pending')
            """,
            new { hash, path, scope, projectId, workspaceId },
            cancellationToken: TestContext.Current.CancellationToken));
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT id FROM entries WHERE hash = @hash", new { hash },
            cancellationToken: TestContext.Current.CancellationToken));
    }

    private sealed record ColumnRow(string Name, string Type, long NotNull, long Pk);
}
