using AiRaccoon.Core.Ingestion;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Data.Sqlite;
using Shouldly;
using Xunit;
using xRetry.v3;
using AiRaccoon.Core.Memory;

namespace AiRaccoon.Tests.Integration.Ingestion;

/// <summary>
///     `ai-raccoon.ignore` honored by `ingest_directory` (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md
///     §2.1/§5.2): ignored files are never ingested, and the ignore file itself never produces a row.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class FileIngestorIgnoreTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly SqliteConnectionFactory _factory;
    private readonly FileIngestor _ingestor;
    private readonly string _testDir;

    public FileIngestorIgnoreTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"airaccoon_ignore_dir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);

        var opts = new InfrastructureOptions { DataRoot = _testDir, Rid = "osx-arm64", Scope = InstallScope.User };
        _factory = new SqliteConnectionFactory(opts, NullKeyProvider.Resolver(opts));
        _conn = _factory.OpenBankAsync(CancellationToken.None).GetAwaiter().GetResult();

        var sourceStore = new SqliteMemorySourceStore(_factory);
        var matcher = new FileTypeMatcher([new MarkdownFileTypeHandler(TestData.RealMarkdownChunker())]);
        _ingestor = new FileIngestor(matcher, sourceStore, TimeProvider.System, TestData.CreateEmbeddingService(),
            TestIgnoreRules.Create(), NullCodeFileTypeMatcher.Instance, NullCodeIngestor.Instance,
            NullWatchStore.Instance, NullEmbedDrainPump.Instance, new IndexableFileWalk(), TestData.SharedScope, new EntryKindClassifier());

        using var scopeCmd = _conn.CreateCommand();
        scopeCmd.CommandText = "INSERT INTO settings (key, value) VALUES (@key, @scope);";
        scopeCmd.Parameters.AddWithValue("@key", IngestScopeKeys.ScopeGlobal);
        scopeCmd.Parameters.AddWithValue("@scope", IngestScopeKeys.Serialize([_testDir]));
        scopeCmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _conn.Dispose();
        TestData.DeleteTempRoot(_testDir);
    }

    [RetryFact]
    public async Task IngestDirectoryAsync_IgnoreFileAtRoot_SkipsMatchedPaths_IngestsTheRest()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, IgnoreRulesProvider.FileName), "secret.md\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "secret.md"), "# do not index",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "keep.md"), "# index me",
            TestContext.Current.CancellationToken);

        var count = await _ingestor.IngestDirectoryAsync(_conn, "test_project", _testDir, null,
            TestContext.Current.CancellationToken);

        count.Indexed.ShouldBe(1);
        var paths = SelectSourceFiles();
        paths.ShouldContain(Path.Combine(_testDir, "keep.md"));
        paths.ShouldNotContain(Path.Combine(_testDir, "secret.md"));
        // The ignore file itself is never content.
        paths.ShouldNotContain(p => p.EndsWith(IgnoreRulesProvider.FileName, StringComparison.Ordinal));
    }

    /// <summary>The directory walk never enters a deny-set or hidden directory, so an unreadable one cannot fail the ingest.</summary>
    [RetryFact]
    public async Task IngestDirectoryAsync_UnreadableDeniedAndHiddenDirectories_AreNeverEntered()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX permission bits do not exist on Windows.
        }

        await File.WriteAllTextAsync(Path.Combine(_testDir, "keep.md"), "# index me",
            TestContext.Current.CancellationToken);
        var blocked = new[] { Path.Combine(_testDir, "node_modules"), Path.Combine(_testDir, ".git") };
        foreach (var dir in blocked)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "inner.md"), "# never", TestContext.Current.CancellationToken);
            File.SetUnixFileMode(dir, UnixFileMode.None);
        }

        try
        {
            var count = await _ingestor.IngestDirectoryAsync(_conn, "test_project", _testDir, null,
                TestContext.Current.CancellationToken);

            count.Indexed.ShouldBe(1);
        }
        finally
        {
            foreach (var dir in blocked)
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    /// <summary>
    ///     WP2 (docs/work/records/indexed/2026-08-23-post-delta-4-plan.md §WP2): the walk root's ignore file is
    ///     loaded at the walk root itself, so an ancestor's `ai-raccoon.ignore` — the one covering a
    ///     registered watch — has no effect when `ingest_directory` targets a nested
    ///     subdirectory. `IngestFileAsync` already resolves this ancestor via
    ///     `ResolveIgnoreRootAsync`; the directory walk must do the same.
    /// </summary>
    [RetryFact]
    public async Task IngestDirectoryAsync_AncestorWatchRootIgnoreFile_SkipsMatchedPathsUnderNestedWalkRoot()
    {
        var subDir = Path.Combine(_testDir, "sub");
        var skipDir = Path.Combine(subDir, "skip");
        Directory.CreateDirectory(skipDir);
        await File.WriteAllTextAsync(Path.Combine(_testDir, IgnoreRulesProvider.FileName), "sub/skip/**\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(skipDir, "secret.md"), "# do not index",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(subDir, "keep.md"), "# index me",
            TestContext.Current.CancellationToken);

        var watchStore = await RegisterWatchAsync(_testDir);
        var ingestor = CreateIngestorWithWatchStore(watchStore);

        await ingestor.IngestDirectoryAsync(_conn, "test_project", subDir, null,
            TestContext.Current.CancellationToken);

        var paths = SelectSourceFiles();
        paths.ShouldContain(Path.Combine(subDir, "keep.md"));
        paths.Count(p => p.StartsWith(skipDir, StringComparison.Ordinal)).ShouldBe(0,
            "the ancestor watch root's ignore file must exclude sub/skip/** from a walk of sub/");
    }

    /// <summary>
    ///     B1 (PR #532 review): a walk root's OWN ignore file must still be honored even when an
    ///     ancestor scope entry admits it and carries no ignore file of its own —
    ///     <see cref="ResolveIgnoreRootAsync" />'s ancestor resolution must never suppress the
    ///     walk root's own `ai-raccoon.ignore` (docs/reference/agent-memory-server.md:283-284,
    ///     docs/features/code-corpus/code-corpus.feature:73).
    /// </summary>
    [RetryFact]
    public async Task IngestDirectoryAsync_WalkRootOwnIgnoreFile_TakesPrecedenceOverAncestorScopeEntry()
    {
        var subDir = Path.Combine(_testDir, "src");
        Directory.CreateDirectory(subDir);
        // No ai-raccoon.ignore at _testDir (the admitting scope entry) — only at the walk root.
        await File.WriteAllTextAsync(Path.Combine(subDir, IgnoreRulesProvider.FileName), "secret.md\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(subDir, "secret.md"), "# do not index",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(subDir, "keep.md"), "# index me",
            TestContext.Current.CancellationToken);

        await _ingestor.IngestDirectoryAsync(_conn, "test_project", subDir, null,
            TestContext.Current.CancellationToken);

        var paths = SelectSourceFiles();
        paths.ShouldContain(Path.Combine(subDir, "keep.md"));
        paths.ShouldNotContain(Path.Combine(subDir, "secret.md"),
            "the walk root's own ignore file must win even when the ancestor scope entry has none");
    }

    /// <summary>
    ///     Code and memory files deleted after the walk listed them are skipped; the rest of the
    ///     directory still ingests.
    /// </summary>
    [RetryFact]
    public async Task IngestDirectoryAsync_FilesDeletedAfterTheWalk_AreSkipped()
    {
        var trigger = Path.Combine(_testDir, "a.cs");
        var goneCode = Path.Combine(_testDir, "b.cs");
        var goneMemory = Path.Combine(_testDir, "c.md");
        var kept = Path.Combine(_testDir, "d.md");
        foreach (var file in new[] { trigger, goneCode, goneMemory, kept })
        {
            await File.WriteAllTextAsync(file, "# content", TestContext.Current.CancellationToken);
        }

        var sourceStore = new SqliteMemorySourceStore(_factory);
        var matcher = new FileTypeMatcher([new MarkdownFileTypeHandler(TestData.RealMarkdownChunker())]);
        var ingestor = new FileIngestor(matcher, sourceStore, TimeProvider.System, TestData.CreateEmbeddingService(),
            TestIgnoreRules.Create(), new CsCodeFiles(), new DeletingCodeIngestor(trigger, [goneCode, goneMemory]),
            NullWatchStore.Instance, NullEmbedDrainPump.Instance, new IndexableFileWalk(), TestData.SharedScope, new EntryKindClassifier());

        var result = await ingestor.IngestDirectoryAsync(_conn, "test_project", _testDir, null,
            TestContext.Current.CancellationToken);

        result.Indexed.ShouldBe(1);
        SelectSourceFiles().ShouldBe([kept]);
    }

    private sealed class CsCodeFiles : ICodeFileTypeMatcher
    {
        public bool IsCodeFile(string path) => path.EndsWith(".cs", StringComparison.Ordinal);
    }

    /// <summary>Reads each code file like the real ingestor; ingesting <paramref name="trigger" /> deletes files the walk already listed.</summary>
    private sealed class DeletingCodeIngestor(string trigger, string[] victims) : ICodeIngestor
    {
        public async Task<CodeIngestResult> IngestFileAsync(SqliteConnection connection, string projectId, string path,
            CancellationToken cancellationToken, IReadOnlyList<string>? scope = null)
        {
            await File.ReadAllTextAsync(path, cancellationToken);
            if (path == trigger)
            {
                foreach (var victim in victims)
                {
                    File.Delete(victim);
                }
            }

            return new CodeIngestResult(0, false);
        }
    }

    private FileIngestor CreateIngestorWithWatchStore(IWatchStore watchStore)
    {
        var sourceStore = new SqliteMemorySourceStore(_factory);
        var matcher = new FileTypeMatcher([new MarkdownFileTypeHandler(TestData.RealMarkdownChunker())]);
        return new FileIngestor(matcher, sourceStore, TimeProvider.System, TestData.CreateEmbeddingService(),
            TestIgnoreRules.Create(), NullCodeFileTypeMatcher.Instance, NullCodeIngestor.Instance,
            watchStore, NullEmbedDrainPump.Instance, new IndexableFileWalk(), TestData.SharedScope, new EntryKindClassifier());
    }

    private async Task<IWatchStore> RegisterWatchAsync(string path)
    {
        var watchStore = new WatchStore(_factory, TestData.SharedScope);
        await watchStore.AddWatchAsync("test_project", path, 0, 0, TestContext.Current.CancellationToken);
        return watchStore;
    }

    private List<string> SelectSourceFiles()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT source_file FROM entries";
        using var reader = cmd.ExecuteReader();
        var results = new List<string>();
        while (reader.Read())
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }
}
