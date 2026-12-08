using System.Text.Json;
using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;
using SqliteMemoryStore = AiRaccoon.Infrastructure.Sqlite.Memory.SqliteMemoryStore;

namespace AiRaccoon.Tests.Integration;

[Trait(TestCategories.Category, TestCategories.Retrieval)]
[Trait(TestCategories.Speed, TestCategories.Nightly)]
public sealed class RetrievalBaselineTests : IDisposable
{
    private const string ProjectId = "ai-raccoon"; // matches PROJECT_ID in scripts/src/corpus_config.py
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 4, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Wave 0 corpus-exclusion markers (docs/plans/retrieval-improvement-c.md §0): docs/work/, docs/state.json + .ai-badger/state.json, docs/now.md + .remember/now.md.</summary>
    /// <remarks>Provenance now lives in the source_file column, so the markers are matched
    /// against source_file — a bare value scan would false-positive on legitimate prose mentions.</remarks>
    private static readonly string[] ExcludedContentMarkers =
    [
        "docs/work/", "docs/state.json", "docs/now.md",
        ".ai-badger/state.json", ".remember/now.md"
    ];

    private readonly string _dataRoot;
    private readonly SqliteConnectionFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private readonly ITestOutputHelper _output;
    private readonly SqliteMemoryStore _store;

    public RetrievalBaselineTests(ITestOutputHelper output)
    {
        _output = output;

        // The regenerated DB carries provider='local', so SearchAsync embeds queries locally and needs
        // the bundled ONNX model provisioned before any search runs.
        var ensured = TestData.CreateBundledModel().EnsureAsync().GetAwaiter().GetResult();
        if (!ensured.AllPresent)
        {
            throw new InvalidOperationException(
                $"Bundled embedding model missing: {string.Join("; ", ensured.Errors)}");
        }

        _dataRoot = CreateTempRoot();

        var bundledDb = ResolveBundledDbPath();
        var dbPath = Path.Combine(_dataRoot, "memory.db");
        File.Copy(bundledDb, dbPath);

        _factory = new SqliteConnectionFactory(
            new InfrastructureOptions { DataRoot = _dataRoot, Rid = "osx-arm64", Scope = InstallScope.User },
            NullKeyProvider.Resolver(new InfrastructureOptions { DataRoot = _dataRoot, Rid = "osx-arm64", Scope = InstallScope.User }));
        _store = TestData.CreateMemoryStore(_factory, NullLogger<SqliteMemoryStore>.Instance, new SqliteMemorySourceStore(_factory), TestData.RealMarkdownChunker(), new FakeTimeProvider(FixedNow),
            TestData.CreateEmbeddingService(), null, null, null, null, null, null, null);
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    [RetryFact]
    public async Task RunAllBaselineQueries_ReportsMatchStatistics()
    {
        var queries = LoadQueries();
        queries.ShouldNotBeEmpty("baseline-queries.json should contain queries");

        var (hashMap, fileHashes) = LoadDerivedHashMap(queries);

        _output.WriteLine(
            $"Loaded {queries.Length} baseline queries, {hashMap.Count} hash-map chunks across {fileHashes.Count} files");

        var stats = await _store.GetStatsAsync(ProjectId, TestContext.Current.CancellationToken);
        _output.WriteLine($"Database has {stats.EntryCount} entries, {stats.PendingCount} pending embeds");

        var scored = new List<QueryResult>();
        var totalWithResults = 0;
        var exactMatchesAtTop3 = 0;
        var fileMatchesAtTop3 = 0;
        var expectedSourceQueryCount = queries.Count(q => !string.IsNullOrWhiteSpace(q.ExpectedSource));

        foreach (var query in queries)
        {
            var searchQuery = new SearchQuery(ProjectId, query.Query, SearchScope.Project,
                Limit: query.SearchLimit, MinRelativeScore: 0.0);
            var results = (await _store.SearchAsync(searchQuery, TestContext.Current.CancellationToken)).Results;

            var (exactMatch, fileMatch, firstExactRank, firstFileRank) =
                MapResults(query, results, hashMap, fileHashes, out var mappedResults);

            if (mappedResults.Count > 0)
            {
                totalWithResults++;
            }

            if (firstExactRank is not null && firstExactRank <= 3)
            {
                exactMatchesAtTop3++;
            }

            if (firstFileRank is not null && firstFileRank <= 3)
            {
                fileMatchesAtTop3++;
            }

            if (query.ExpectedSource is not null)
            {
                _output.WriteLine(
                    $"{query.Id}: expected '{query.ExpectedSource}' exact@{firstExactRank?.ToString() ?? "-"} file@{firstFileRank?.ToString() ?? "-"}");
            }

            scored.Add(new QueryResult(query.Id, query.Category, query.Query,
                query.ExpectedSource, query.ExpectedKnowledge,
                exactMatch, fileMatch,
                [.. results.Take(5).Select(r => r.Hash)],
                mappedResults));
        }

        _output.WriteLine($"Results: {totalWithResults}/{queries.Length} queries returned results");

        totalWithResults.ShouldBeGreaterThanOrEqualTo(1,
            "at least one query should return results from the pre-built database");

        var exactRate = expectedSourceQueryCount == 0 ? 0.0 : (double)exactMatchesAtTop3 / expectedSourceQueryCount;
        var fileRate = expectedSourceQueryCount == 0 ? 0.0 : (double)fileMatchesAtTop3 / expectedSourceQueryCount;
        _output.WriteLine($"Exact-chunk match rate @3: {exactMatchesAtTop3}/{expectedSourceQueryCount} ({exactRate:P1})");
        _output.WriteLine($"File-level match rate @3: {fileMatchesAtTop3}/{expectedSourceQueryCount} ({fileRate:P1})");

        var baseline = new BaselineReport(ProjectId, FixedNow,
            queries.Length, totalWithResults,
            expectedSourceQueryCount, exactMatchesAtTop3, fileMatchesAtTop3,
            exactRate, fileRate, scored);

        // Emit the machine-readable report first so a failing run still leaves the artifact for
        // inspection (bin-only; the temp _dataRoot is a throwaway copy).
        var binPath = Path.Combine(AppContext.BaseDirectory, "scored-baseline.json");
        await File.WriteAllTextAsync(binPath, JsonSerializer.Serialize(baseline, _jsonOptions),
            TestContext.Current.CancellationToken);
        _output.WriteLine($"Baseline written to {binPath}");

        // The report must carry the computed counts, not hardcoded placeholders (docs/plans/retrieval-improvement-c.md §0).
        baseline.ExpectedSourceMatchesAtTop3.ShouldBe(exactMatchesAtTop3);
        baseline.ExpectedSourceFileMatchesAtTop3.ShouldBe(fileMatchesAtTop3);

        // At least one query must find its exact expected chunk, and one a chunk of the expected file,
        // in the top 3; the >=80% target is a later gate, not Wave 0 (docs/plans/retrieval-improvement-c.md §0).
        exactMatchesAtTop3.ShouldBeGreaterThanOrEqualTo(1,
            "at least one query should match its expected chunk (exact hash match) at rank <= 3");
        fileMatchesAtTop3.ShouldBeGreaterThanOrEqualTo(1,
            "at least one query should match a chunk of its expected file at rank <= 3");
    }

    [RetryFact]
    public async Task CorpusIntegrity_ExcludedContentAbsent()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        foreach (var marker in ExcludedContentMarkers)
        {
            var count = await CountSourceFileLikeAsync(connection, marker);
            count.ShouldBe(0,
                $"corpus must not contain excluded content marker '{marker}' (plan C step 5); found {count} rows");
        }
    }

    [RetryFact]
    public async Task CorpusIntegrity_AllEntriesEmbedded()
    {
        var stats = await _store.GetStatsAsync(ProjectId, TestContext.Current.CancellationToken);
        stats.PendingCount.ShouldBe(0,
            $"Wave 0 requires a fully embedded corpus (embed_state='embedded'); {stats.PendingCount} entries still pending");
        _output.WriteLine($"Corpus: {stats.EntryCount} entries, {stats.PendingCount} pending");
    }

    /// <summary>
    ///     Derivation guarantees resolution for every expectedSource — LoadDerivedHashMap throws if
    ///     any baseline-queries.json expectedSource can't be resolved against the live corpus, so this
    ///     asserts the DB-level (source_file) presence that derivation alone doesn't check.
    /// </summary>
    [RetryFact]
    public async Task CorpusIntegrity_ExpectedSourcesPresent()
    {
        var queries = LoadQueries();
        var expected = queries.Where(q => !string.IsNullOrWhiteSpace(q.ExpectedSource)).ToArray();
        expected.Length.ShouldBeGreaterThanOrEqualTo(1,
            "baseline-queries.json should carry expectedSource entries");

        // Throws (failing the test) if any expectedSource has no resolvable chunk in the corpus.
        LoadDerivedHashMap(queries);

        // The regenerated corpus stores provenance in the source_file column (docs/plans/retrieval-improvement-c.md §3),
        // so each expected source's file must appear as a source_file in at least one entry.
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        foreach (var query in expected)
        {
            var count = await CountSourceFileLikeAsync(connection, SourceFileMarker(query.ExpectedSource!));
            count.ShouldBeGreaterThanOrEqualTo(1,
                $"{query.Id}: expectedSource '{query.ExpectedSource}' not found in the corpus");
        }
    }

    /// <summary>
    ///     WP4b (docs/plans/2026-08-14-code-quality-improvement-plan.md): the retired
    ///     CorpusIntegrity_HashMapMatchesDatabaseCounts asserted the committed scripts/chunk-hash-map.json
    ///     — a full structured-path -&gt; hash enumeration of every chunk produced by the old Python
    ///     re-chunker — stayed in 1:1 parity with the DB. That artifact and the pipeline that produced
    ///     it are retired; the production FileIngestor doesn't emit an equivalent full-corpus map, and
    ///     the "one hash per structured path" bijection it relied on isn't well-defined under the new
    ///     chunker (WP7's token-budget splitting produces 215 (source_file, heading_path) groups with
    ///     more than one distinct-hash chunk in this corpus, measured via direct query). The one
    ///     surviving, still-meaningful assertion is kept here.
    /// </summary>
    [RetryFact]
    public async Task CorpusIntegrity_StoreReportedCountMatchesEntriesTable()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        var rows = await ReadEntryRowsAsync(connection, TestContext.Current.CancellationToken);
        var stats = await _store.GetStatsAsync(ProjectId, TestContext.Current.CancellationToken);

        stats.EntryCount.ShouldBe(rows.Count, "store-reported entry count must match the entries table");
    }

    [RetryFact]
    public async Task CorpusIntegrity_HashContractContentHashMatches()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        var rows = await ReadEntryRowsAsync(connection, TestContext.Current.CancellationToken);

        // FR-NM-7 (see docs/work/records/wip/features-native-memory/native-memory.feature) contract: stored hash == ContentHash.Of(path, value), where the committed
        // corpus's path is the hash-derived filename (SHA256(content).hex() + ".md").
        var mismatches = rows
            .Where(r => !string.Equals(ContentHash.Of(r.Path, r.Value), r.Hash, StringComparison.Ordinal))
            .Select(r => $"{r.Path}: stored {r.Hash[..12]}… != ContentHash.Of {ContentHash.Of(r.Path, r.Value)[..12]}…")
            .ToList();
        mismatches.ShouldBeEmpty($"every stored entry hash must satisfy ContentHash.Of(path, value); {string.Join("; ", mismatches.Take(3))}");
    }

    /// <summary>
    ///     WP4b (docs/plans/2026-08-14-code-quality-improvement-plan.md): the retired half of this
    ///     test compared the legacy `section` column against scripts/chunk-hash-map.json's '#section'
    ///     structured-path part. The production FileIngestor never writes `section` (verified: 0/2518
    ///     rows populated in the regenerated corpus) — `heading_path` is its replacement — so that
    ///     comparison was comparing "always false" to "always false" via a stale artifact; it could not
    ///     fail on any real regression. Dropped rather than nursed; the source_file assertion below is
    ///     still real and is kept.
    /// </summary>
    [RetryFact]
    public async Task CorpusIntegrity_SourceFilePopulated()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        var rows = await ReadEntryRowsAsync(connection, TestContext.Current.CancellationToken);

        rows.Count(r => string.IsNullOrWhiteSpace(r.SourceFile)).ShouldBe(0,
            "every entry must carry source_file provenance (Wave 2)");
        var withHeadingPath = rows.Count(r => !string.IsNullOrWhiteSpace(r.Section));
        _output.WriteLine(
            $"Source identity: {rows.Count} entries, {rows.Select(r => r.SourceFile).Distinct().Count()} distinct files, {withHeadingPath} with a legacy `section` value");
    }

    [RetryFact]
    public async Task NegativeTests_H1H3_CorpusExcludesTargetContent()
    {
        var queries = LoadQueries();
        var negatives = queries.Where(q => q.NegativeTest).ToArray();
        negatives.Length.ShouldBe(3, "H1-H3 are the committed negative tests");
        negatives.Select(q => q.Id).OrderBy(id => id, StringComparer.Ordinal).ShouldBe(["H1", "H2", "H3"]);

        // H1/H2 targets (state.json, now.md) are pinned by CorpusIntegrity_ExcludedContentAbsent;
        // H3 targets the jsaa AppHost configuration — no AppHost/program-code files may be ingested.
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);
        (await CountSourceFileLikeAsync(connection, "%apphost%")).ShouldBe(0,
            "AppHost configuration must stay out of the corpus (H3 non-evidential)");
        (await CountSourceFileLikeAsync(connection, "%.cs")).ShouldBe(0,
            "program-code files must stay out of the corpus (H3 non-evidential)");
    }

    [RetryFact]
    public async Task CorpusIntegrity_SourceIdPopulatedForAllEntries()
    {
        await using var connection = await _factory.OpenBankAsync(TestContext.Current.CancellationToken);

        // After migration v4→v5, every entry must have a valid source_id.
        var nullCount = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM entries WHERE source_id IS NULL", cancellationToken: TestContext.Current.CancellationToken));
        nullCount.ShouldBe(0,
            "every entry in the committed corpus must have source_id populated after v5 migration");

        // Every source_id must reference a real memory_source row.
        var orphanCount = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM entries e LEFT JOIN memory_source ms ON e.source_id = ms.id WHERE ms.id IS NULL",
            cancellationToken: TestContext.Current.CancellationToken));
        orphanCount.ShouldBe(0, "no entry may have a source_id pointing to a nonexistent memory_source row");
    }

    [RetryFact]
    public async Task CorpusIntegrity_FtsSearchStillWorks_AfterSourceNormalization()
    {
        // FTS bm25 search must still return results after source normalization.
        // This is a smoke test: search for a term that exists in the corpus.
        var stats = await _store.GetStatsAsync(ProjectId, TestContext.Current.CancellationToken);
        if (stats.EntryCount == 0)
        {
            return; // empty corpus can't test FTS
        }

        var results = (await _store.SearchAsync(
            new SearchQuery(ProjectId, "memory", SearchScope.Project, Limit: 5, MinRelativeScore: 0.0),
            TestContext.Current.CancellationToken)).Results;
        results.ShouldNotBeEmpty("FTS bm25 search must still return results after source normalization");
        results.Any(r => r.SourceFile is not null).ShouldBeTrue(
            "search results must still carry SourceFile from the denormalized column");
    }

    /// <summary>'docs:adr:0011-frontend-chassis-stack.md#decision' → '0011-frontend-chassis-stack.md' (the file's tail).</summary>
    private static string SourceFileMarker(string expectedSource)
    {
        var filePart = expectedSource.Split('#')[0];
        return filePart.Split(':')[^1];
    }

    private static (bool ExactMatch, bool FileMatch, int? FirstExactRank, int? FirstFileRank) MapResults(
        BaselineQuery query, IReadOnlyList<MemorySearchResult> results,
        Dictionary<string, string> hashMap, Dictionary<string, HashSet<string>> fileHashes,
        out List<ResultEntry> mappedResults)
    {
        var exactMatch = false;
        var fileMatch = false;
        int? firstExactRank = null;
        int? firstFileRank = null;
        mappedResults = [];

        foreach (var (result, index) in results.Select((r, i) => (r, i)))
        {
            var rank = index + 1;
            var isExact = query.ExpectedSource is not null
                          && hashMap.TryGetValue(query.ExpectedSource, out var expectedHash)
                          && string.Equals(result.Hash, expectedHash, StringComparison.Ordinal);
            var isFile = query.ExpectedSource is not null
                         && fileHashes.TryGetValue(FileKey(query.ExpectedSource), out var fileSet)
                         && fileSet.Contains(result.Hash);

            if (isExact)
            {
                exactMatch = true;
                firstExactRank ??= rank;
            }

            if (isFile)
            {
                fileMatch = true;
                firstFileRank ??= rank;
            }

            mappedResults.Add(new ResultEntry(rank, result.Hash, result.Ranking, result.Path,
                result.Snippet, isExact, isFile));
        }

        return (exactMatch, fileMatch, firstExactRank, firstFileRank);
    }

    /// <summary>'docs:adr:0011-frontend-chassis-stack.md#decision' → 'docs:adr:0011-frontend-chassis-stack.md'.</summary>
    private static string FileKey(string structuredPath) => structuredPath.Split('#')[0];

    private static async Task<int> CountSourceFileLikeAsync(SqliteConnection connection, string marker)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM entries WHERE source_file LIKE '%' || $marker || '%'";
        command.Parameters.AddWithValue("$marker", marker);
        var result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return Convert.ToInt32(result);
    }

    /// <summary>All entry hashes/paths/values with provenance — the raw material for the Wave 5a integrity assertions (see docs/plans/retrieval-improvement-c.md §3 Wave 5a).</summary>
    private static async Task<List<EntryRow>> ReadEntryRowsAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<EntryRow>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT hash, path, value, section, source_file FROM entries";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new EntryRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return rows;
    }

    /// <summary>
    ///     Derives the expected-source hash map and per-file hash sets directly from the regenerated
    ///     corpus (WP4b, docs/plans/2026-08-14-code-quality-improvement-plan.md), instead of the
    ///     retired scripts/chunk-hash-map.json. See <see cref="CorpusHashMap" />.
    /// </summary>
    private (Dictionary<string, string> HashMap, Dictionary<string, HashSet<string>> FileHashes) LoadDerivedHashMap(
        IReadOnlyList<BaselineQuery> queries) =>
        CorpusHashMap.Build(
            Path.Combine(_dataRoot, "memory.db"),
            queries.Where(q => q.ExpectedSource is not null).Select(q => q.ExpectedSource!));

    private static string ResolveBundledDbPath()
    {
        // The docs-memory.db is copied to the output directory by the build
        var outputDir = AppContext.BaseDirectory;
        var path = Path.Combine(outputDir, "Resources", "docs-memory.db");
        if (File.Exists(path))
        {
            return path;
        }

        // Fallback: look for it relative to the project root during development
        var devFallback = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "Resources", "docs-memory.db");
        return Path.GetFullPath(devFallback);
    }

    private static BaselineQuery[] LoadQueries()
    {
        var projectRoot = FindProjectRoot();
        var queriesPath = Path.Combine(projectRoot, "scripts", "baseline-queries.json");
        if (!File.Exists(queriesPath))
        {
            return
            [
                new BaselineQuery("C1", "Invariants & Conventions", "Is TDD required?",
                    "ai-badger:invariants/tdd-mandatory.md",
                    "Yes — Write a failing, behavior-focused test before any production code change",
                    "project", 5, false)
            ];
        }

        var json = File.ReadAllText(queriesPath);
        return JsonSerializer.Deserialize<BaselineQuery[]>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
    }

    private static string FindProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AiRaccoon.slnx"))
                || File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return AppContext.BaseDirectory;
    }

    private static string CreateTempRoot() => TestData.CreateTempRoot();

    public sealed record BaselineQuery(
        string Id,
        string Category,
        string Query,
        string? ExpectedSource,
        string? ExpectedKnowledge,
        string Scope,
        int SearchLimit,
        bool NegativeTest);

    public sealed record QueryResult(
        string Id,
        string Category,
        string Query,
        string? ExpectedSource,
        string? ExpectedKnowledge,
        bool IsExpectedSource,
        bool IsExpectedSourceFile,
        IReadOnlyList<string> Top5Hashes,
        IReadOnlyList<ResultEntry> Results);

    public sealed record ResultEntry(
        int Rank,
        string Hash,
        double Ranking,
        string Path,
        string Snippet,
        bool IsExpectedSource,
        bool IsExpectedSourceFile);

    /// <summary>One committed-corpus row: identity, content, and provenance (Wave 5a integrity assertions; see docs/plans/retrieval-improvement-c.md §3 Wave 5a).</summary>
    public sealed record EntryRow(
        string Hash,
        string Path,
        string Value,
        string? Section,
        string? SourceFile);

    public sealed record BaselineReport(
        string ProjectId,
        DateTimeOffset ExportedAt,
        int QueryCount,
        int QueriesWithResults,
        int ExpectedSourceQueryCount,
        int ExpectedSourceMatchesAtTop3,
        int ExpectedSourceFileMatchesAtTop3,
        double ExpectedSourceMatchRateAtTop3,
        double ExpectedSourceFileMatchRateAtTop3,
        IReadOnlyList<QueryResult> QueryResults);
}
