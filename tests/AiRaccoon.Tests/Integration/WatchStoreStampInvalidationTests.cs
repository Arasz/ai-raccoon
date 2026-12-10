using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using Dapper;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration;

/// <summary>
///     ADR-0168 decision 3, repair half: a full re-scan drops the recorded size and write time so the
///     next digest reads the file again. A watch can be a single file, and that file's own row is part
///     of the subtree the scan covers — a range that started at <c>path + "/"</c> would leave it behind.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class WatchStoreStampInvalidationTests
{
    private const string Project = "acme";

    [RetryFact]
    public async Task InvalidateFileStampsAsync_OnAFileWatch_ClearsThatFilesOwnRowAndNoSibling()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        await stack.InsertAsync("/data/report.md", ct);
        await stack.InsertAsync("/data-other/notes.md", ct);

        await stack.Store.InvalidateFileStampsAsync(Project, "/data/report.md", ct);

        var watched = await stack.Store.GetFileFingerprintAsync(Project, "/data/report.md", ct);
        watched.ShouldNotBeNull();
        watched.Size.ShouldBeNull("a file watch is its own subtree, so the scan clears its row");
        watched.Mtime.ShouldBeNull();
        watched.Hash.ShouldBe("h", "only the metadata is dropped: the hash stays until the next digest replaces it");

        var other = await stack.Store.GetFileFingerprintAsync(Project, "/data-other/notes.md", ct);
        other.ShouldNotBeNull();
        other.Size.ShouldBe(5, "a sibling sharing a name prefix is a different watch and keeps its stamp");
        other.Mtime.ShouldBe(1234);
    }

    [RetryFact]
    public async Task InvalidateFileStampsAsync_OnADirectoryWatch_ClearsTheRowAtThePathAndItsDescendants()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        await stack.InsertAsync("/data", ct);
        await stack.InsertAsync("/data/report.md", ct);
        await stack.InsertAsync("/data/docs/deep.md", ct);
        await stack.InsertAsync("/data-other/notes.md", ct);

        await stack.Store.InvalidateFileStampsAsync(Project, "/data", ct);

        (await stack.Store.GetFileFingerprintAsync(Project, "/data", ct))!.Size.ShouldBeNull();
        (await stack.Store.GetFileFingerprintAsync(Project, "/data/report.md", ct))!.Size.ShouldBeNull();
        (await stack.Store.GetFileFingerprintAsync(Project, "/data/docs/deep.md", ct))!.Size.ShouldBeNull();
        (await stack.Store.GetFileFingerprintAsync(Project, "/data-other/notes.md", ct))!.Size.ShouldBe(5);
    }

    /// <summary>
    ///     ADR-0168 decision 3/4: the unchanged path refreshes only the timestamp, and only while the row
    ///     still holds the state it checked. Only a process that read the content may store a hash.
    /// </summary>
    [RetryFact]
    public async Task TouchFileStampAsync_MovesOnlyTheTimestamp_WhileTheRowHoldsTheCheckedState()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        await stack.InsertAsync("/data/report.md", ct);

        var touched = await stack.Store.TouchFileStampAsync(Project, "/data/report.md", "h", 5, 1234, 200, ct);

        touched.ShouldBeTrue();
        var after = await stack.Store.GetFileFingerprintAsync(Project, "/data/report.md", ct);
        after!.UpdatedAt.ShouldBe(200);
        after.Hash.ShouldBe("h");
        after.Size.ShouldBe(5);
        after.Mtime.ShouldBe(1234);
    }

    [RetryFact]
    public async Task TouchFileStampAsync_ReportsFalseAndWritesNothing_WhenTheRowMoved()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        await stack.InsertAsync("/data/report.md", ct);

        var touched = await stack.Store.TouchFileStampAsync(Project, "/data/report.md", "h", 6, 1234, 200, ct);

        touched.ShouldBeFalse("a size that no longer matches means another process stored a new state");
        (await stack.Store.GetFileFingerprintAsync(Project, "/data/report.md", ct))!.UpdatedAt.ShouldBe(100,
            "nothing was written, so the row still records when it was last claimed as unchanged");
    }

    /// <summary>
    ///     The post-read skip stamps only the file state of the hash it compared. A row another process
    ///     replaced with different content is left alone, so the bank never records one copy's hash beside
    ///     another copy's write time.
    /// </summary>
    [RetryFact]
    public async Task StampFileIfHashAsync_WritesTheStateOfTheComparedHashOnly()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        await stack.InsertAsync("/data/report.md", ct);

        (await stack.Store.StampFileIfHashAsync(Project, "/data/report.md", "h", 9, 4321, 200, ct)).ShouldBeTrue();
        var stamped = await stack.Store.GetFileFingerprintAsync(Project, "/data/report.md", ct);
        stamped!.Size.ShouldBe(9);
        stamped.Mtime.ShouldBe(4321);
        stamped.UpdatedAt.ShouldBe(200);
        stamped.Hash.ShouldBe("h");

        (await stack.Store.StampFileIfHashAsync(Project, "/data/report.md", "someone-elses", 11, 9999, 300, ct))
            .ShouldBeFalse("the row no longer holds the hash this read compared");
        var untouched = await stack.Store.GetFileFingerprintAsync(Project, "/data/report.md", ct);
        untouched!.Size.ShouldBe(9, "nothing was written");
        untouched.Mtime.ShouldBe(4321);
        untouched.UpdatedAt.ShouldBe(200);
    }

    private sealed class Stack : IDisposable
    {
        private readonly string _dataRoot;

        public Stack()
        {
            _dataRoot = Path.Combine(Path.GetTempPath(), "ai-raccoon-watch-stamps", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dataRoot);
            var options = new InfrastructureOptions { DataRoot = _dataRoot, Rid = "osx-arm64", Scope = InstallScope.User };
            Factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
            Store = new WatchStore(Factory, TestData.SharedScope);
        }

        public SqliteConnectionFactory Factory { get; }

        public WatchStore Store { get; }

        public async Task InsertAsync(string path, CancellationToken cancellationToken)
        {
            await using var connection = await Factory.OpenBankAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO watch_files (project_id, path, file_hash, updated_at, size, mtime)
                VALUES (@projectId, @path, 'h', 100, 5, 1234)
                """, new { projectId = Project, path }, cancellationToken: cancellationToken));
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_dataRoot, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
