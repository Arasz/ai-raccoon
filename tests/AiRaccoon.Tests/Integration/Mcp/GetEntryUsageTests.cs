using AiRaccoon.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.SearchQuality;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sqlite.Code;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tools;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using xRetry.v3;
using Xunit;
using SqliteMemoryStore = AiRaccoon.Infrastructure.Sqlite.Memory.SqliteMemoryStore;

namespace AiRaccoon.Tests.Integration.Mcp;

/// <summary>
///     get_entry with a correlationId records the entry as used for that query. The record is
///     observability: it writes only the search-quality row, never the entry, and it never fails the read.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class GetEntryUsageTests : IAsyncLifetime
{
    private const string ProjectId = "acme";
    private const string CorrelationId = "corr-get-entry";
    private readonly string _dataRoot = TestData.CreateTempRoot("get-entry-usage");
    private SqliteCodeSearchService _codeSearch = null!;
    private SqliteConnectionFactory _factory = null!;
    private ToolGate _gate = null!;
    private SqliteSearchQualityService _quality = null!;
    private SqliteMemoryStore _store = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var options = new InfrastructureOptions { DataRoot = _dataRoot, Rid = "osx-arm64", Scope = InstallScope.User };
        _factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
        _store = TestData.CreateMemoryStore(_factory, NullLogger<SqliteMemoryStore>.Instance,
            new SqliteMemorySourceStore(_factory), TestData.RealMarkdownChunker(),
            new FakeTimeProvider(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero)), new CountingEmbeddingService(),
            null, null, null, null, null, null, null);
        _codeSearch = new SqliteCodeSearchService(_factory, new FakeCodeEmbedder());
        _gate = new ToolGate(new MemoryAccessGuard(_store), new FakePromotionQueue(), new NeverMigratingStore(),
            new AllowingRegistrationGuard(), TestData.ScopeCheck);
        _quality = new SqliteSearchQualityService(_factory, NullLogger<SqliteSearchQualityService>.Instance, TimeProvider.System);
        await using var warm = await _factory.OpenBankAsync(Ct);
    }

    public ValueTask DisposeAsync()
    {
        TestData.DeleteTempRoot(_dataRoot);
        return ValueTask.CompletedTask;
    }

    [RetryFact]
    public async Task WithACorrelationId_RecordsTheUse_AndLeavesTheEntryAsAPlainReadDoes()
    {
        var entry = await _store.WriteAsync(new MemoryWriteRequest(ProjectId, "get entry usage fact"), Ct);
        await _quality.RecordSearchAsync(CorrelationId, "usage fact", "all", ProjectId, "memory", "session-1", 1, [], Ct);
        var tools = Tools(_quality);

        await tools.GetEntry(ProjectId, entry.Hash, "memory", cancellationToken: Ct);
        var afterPlainRead = await EntryRowAsync(entry.Hash);
        var read = await tools.GetEntry(ProjectId, entry.Hash, "memory", CorrelationId, Ct);
        var afterCorrelatedRead = await EntryRowAsync(entry.Hash);

        read.Data!.Hash.ShouldBe(entry.Hash);
        afterCorrelatedRead.ShouldBe(afterPlainRead, "the usage record must not change the entry's rating, access count or TTL");
        (await FollowThroughAsync()).ShouldContain(entry.Hash);
    }

    [RetryFact]
    public async Task AnUnknownCorrelationId_DoesNotFailTheRead()
    {
        var entry = await _store.WriteAsync(new MemoryWriteRequest(ProjectId, "unknown correlation fact"), Ct);

        var read = await Tools(_quality).GetEntry(ProjectId, entry.Hash, "memory", "no-such-query", Ct);

        read.Data!.Hash.ShouldBe(entry.Hash);
    }

    [RetryFact]
    public async Task AFailingRecord_DoesNotFailTheRead()
    {
        var entry = await _store.WriteAsync(new MemoryWriteRequest(ProjectId, "failing record fact"), Ct);
        var broken = Substitute.For<ISearchQualityService>();
        broken.RecordFollowThroughAsync(default!, default!, default!, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("search_quality is unavailable"));

        var read = await Tools(broken).GetEntry(ProjectId, entry.Hash, "memory", CorrelationId, Ct);

        read.Data!.Hash.ShouldBe(entry.Hash);
    }

    private EntryTools Tools(ISearchQualityService quality) => new(_store, _codeSearch, _gate, new EntryKindClassifier(), quality, NullLogger<EntryTools>.Instance);

    private async Task<EntryRow> EntryRowAsync(string hash)
    {
        await using var connection = await _factory.OpenBankAsync(Ct);
        return await connection.QuerySingleAsync<EntryRow>(
            "SELECT rating AS Rating, access_count AS AccessCount, last_accessed_at AS LastAccessedAt, ttl_days AS TtlDays FROM entries WHERE hash = @hash",
            new { hash });
    }

    private async Task<string> FollowThroughAsync()
    {
        await using var connection = await _factory.OpenBankAsync(Ct);
        return await connection.QuerySingleAsync<string?>(
            "SELECT follow_through_files FROM search_quality WHERE correlation_id = @CorrelationId", new { CorrelationId }) ?? "";
    }

    private sealed record EntryRow(double? Rating, long? AccessCount, long? LastAccessedAt, long? TtlDays);
}
