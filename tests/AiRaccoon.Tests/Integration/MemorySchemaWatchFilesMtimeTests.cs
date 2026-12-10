using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using Dapper;
using Microsoft.Data.Sqlite;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration;

/// <summary>
///     ADR-0168: <c>watch_files.mtime</c> arrives the way <c>size</c> did — on the digest-gated path,
///     no version bump — and the fingerprint round-trips it through the real SQL.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class MemorySchemaWatchFilesMtimeTests
{
    [RetryFact]
    public async Task FreshBank_WatchFilesHasANullableMtimeColumn()
    {
        await using var connection = await OpenAsync();

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var mtime = (await connection.QueryAsync<(string Name, long NotNull)>(new CommandDefinition(
                """SELECT name, "notnull" FROM pragma_table_info('watch_files')""",
                cancellationToken: TestContext.Current.CancellationToken)))
            .Single(c => c.Name == "mtime");
        mtime.NotNull.ShouldBe(0, "a fingerprint written by a digest that measured no file keeps a null");
    }

    [RetryFact]
    public async Task BankWithoutTheColumn_GainsItOnTheNextOpen_AndKeepsItsRowsWithANullMtime()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE watch_files;
            CREATE TABLE watch_files (
                project_id TEXT NOT NULL, path TEXT NOT NULL, file_hash TEXT NOT NULL,
                updated_at INTEGER NOT NULL, size INTEGER NULL, PRIMARY KEY (project_id, path));
            INSERT INTO watch_files VALUES ('acme', '/repo/a.md', 'h', 100, 7);
            PRAGMA application_id = 0;
            """, cancellationToken: TestContext.Current.CancellationToken));

        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);

        var row = await connection.QuerySingleAsync<(long Size, long? Mtime)>(new CommandDefinition(
            "SELECT size, mtime FROM watch_files WHERE path = '/repo/a.md'",
            cancellationToken: TestContext.Current.CancellationToken));
        row.Size.ShouldBe(7, "the columns are added, never rebuilt: an old fingerprint keeps its size");
        row.Mtime.ShouldBeNull("and gains no write time it never measured");
    }

    /// <summary>
    ///     The one assertion that proves the metadata pre-check can ever fire: the fingerprint record
    ///     must map from the real SQL. A mapping that silently returned null would leave every unit test
    ///     green with the skip never taken.
    /// </summary>
    [RetryFact]
    public async Task Fingerprint_StoredAndReadBack_CarriesTheWriteTimeAndTheHash()
    {
        await using var connection = await OpenAsync();
        await MemorySchema.EnsureAsync(connection, TestContext.Current.CancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO watch_files (project_id, path, file_hash, updated_at) VALUES ('acme', '/repo/a.md', 'h', 100)",
            cancellationToken: TestContext.Current.CancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(MemorySql.UpdateWatchFileStamp,
            new { projectId = "acme", path = "/repo/a.md", size = 5L, mtime = 1234L },
            cancellationToken: TestContext.Current.CancellationToken));

        var fingerprint = await connection.QuerySingleOrDefaultAsync<WatchFileFingerprint>(new CommandDefinition(
            MemorySql.SelectWatchFileFingerprint, new { projectId = "acme", path = "/repo/a.md" },
            cancellationToken: TestContext.Current.CancellationToken));

        fingerprint.ShouldNotBeNull();
        fingerprint.Hash.ShouldBe("h");
        fingerprint.UpdatedAt.ShouldBe(100);
        fingerprint.Size.ShouldBe(5);
        fingerprint.Mtime.ShouldBe(1234);
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        connection.EnableExtensions();
        connection.LoadVector();
        return connection;
    }
}
