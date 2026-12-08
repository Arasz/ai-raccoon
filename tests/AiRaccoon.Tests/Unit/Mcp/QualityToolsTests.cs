using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Fusion;
using AiRaccoon.Core.SearchQuality;
using AiRaccoon.Tools;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     record_usage stays thin: gate check, service call, envelope wrap — nothing else
///     (mcp-thin). P4 pins the servedRank passthrough: the tool forwards the rank verbatim
///     and defaults it to null when the caller never saw one.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class QualityToolsTests
{
    private readonly FakeToolGate _gate = new();
    private readonly CapturingQualityService _quality = new();
    private readonly QualityTools _tools;

    public QualityToolsTests()
    {
        _tools = new QualityTools(_quality, _gate);
    }

    [Fact]
    public async Task RecordFollowThrough_ForwardsServedRankVerbatim()
    {
        await _tools.RecordUsage("proj-a", "corr-1", [new QualityTools.UsedItem("/file.md", 3)], cancellationToken: TestContext.Current.CancellationToken);

        _quality.LastCorrelationId.ShouldBe("corr-1");
        _quality.LastFilePath.ShouldBe("/file.md");
        _quality.LastServedRank.ShouldBe(3);
    }

    [Fact]
    public async Task RecordFollowThrough_OmittedRank_PassesNull()
    {
        await _tools.RecordUsage("proj-a", "corr-1", [new QualityTools.UsedItem("/file.md")], cancellationToken: TestContext.Current.CancellationToken);

        _quality.LastServedRank.ShouldBeNull();
    }

    [Fact]
    public async Task RecordFollowThrough_RequiresWriteAccess_ForTheCallingProject()
    {
        await _tools.RecordUsage("acme", "corr-1", [new QualityTools.UsedItem("/file.md")], cancellationToken: TestContext.Current.CancellationToken);

        _gate.LastProjectId.ShouldBe("acme");
        _gate.LastRequirement.ShouldBe(AccessRequirement.Write);
        _gate.LastToolName.ShouldBe("record_usage");
    }

    [Fact]
    public async Task RecordUsage_BlankLaterItem_RecordsNothing()
    {
        await Should.ThrowAsync<ArgumentException>(() => _tools.RecordUsage("proj-a", "corr-1",
            [new QualityTools.UsedItem("/valid.md"), new QualityTools.UsedItem("")], grade: 4,
            cancellationToken: TestContext.Current.CancellationToken));

        _quality.LastFilePath.ShouldBeNull("a refused call must not leave a partial usage record");
        _quality.LastCorrelationId.ShouldBeNull("a refused call must not record the grade either");
    }

    [Fact]
    public async Task Grade_ServiceFalseThenTrue_RecordedFollowsTheService()
    {
        _quality.Result = false;
        var refused = await _tools.RecordUsage("proj-a", "corr-1", grade: 4,
            cancellationToken: TestContext.Current.CancellationToken);

        _quality.Result = true;
        var recorded = await _tools.RecordUsage("proj-a", "corr-1", grade: 4,
            cancellationToken: TestContext.Current.CancellationToken);

        refused.Data.ShouldNotBeNull().Recorded.ShouldBeFalse("the service matched no row for this project");
        recorded.Data.ShouldNotBeNull().Recorded.ShouldBeTrue();
    }

    [Fact]
    public async Task FollowThrough_ServiceFalseThenTrue_RecordedFollowsTheService()
    {
        _quality.Result = false;
        var refused = await _tools.RecordUsage("proj-a", "corr-1", [new QualityTools.UsedItem("/file.md")], cancellationToken: TestContext.Current.CancellationToken);

        _quality.Result = true;
        var recorded = await _tools.RecordUsage("proj-a", "corr-1", [new QualityTools.UsedItem("/file.md")], cancellationToken: TestContext.Current.CancellationToken);

        refused.Data.ShouldNotBeNull().Recorded.ShouldBeFalse("the service matched no row for this project");
        recorded.Data.ShouldNotBeNull().Recorded.ShouldBeTrue();
    }

    [Fact]
    public async Task FollowThrough_PassesTheGateCanonicalId()
    {
        _gate.Canonical = "winner";

        await _tools.RecordUsage("loser", "corr-1", [new QualityTools.UsedItem("/file.md")], cancellationToken: TestContext.Current.CancellationToken);

        _quality.LastProjectId.ShouldBe("winner");
    }

    [Fact]
    public async Task Grade_PassesTheGateCanonicalId()
    {
        _gate.Canonical = "winner";

        await _tools.RecordUsage("loser", "corr-1", grade: 4, cancellationToken: TestContext.Current.CancellationToken);

        _quality.LastProjectId.ShouldBe("winner");
    }

    [Fact]
    public async Task RecordUsage_WithNeitherUsedNorGrade_IsRefused()
    {
        await Should.ThrowAsync<ArgumentException>(() =>
            _tools.RecordUsage("proj-a", "corr-1", cancellationToken: TestContext.Current.CancellationToken));
        _quality.LastCorrelationId.ShouldBeNull();
    }

    [Fact]
    public async Task RecordUsage_WithUsedAndGrade_RecordsBoth()
    {
        await _tools.RecordUsage("proj-a", "corr-1", [new QualityTools.UsedItem("abc123", 2)], grade: 5,
            cancellationToken: TestContext.Current.CancellationToken);

        _quality.LastFilePath.ShouldBe("abc123");
        _quality.LastServedRank.ShouldBe(2);
        _quality.Grades.ShouldBe(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task RecordUsage_GradeOutsideOneToFive_IsRefused(int grade)
    {
        await Should.ThrowAsync<ArgumentException>(() =>
            _tools.RecordUsage("proj-a", "corr-1", grade: grade, cancellationToken: TestContext.Current.CancellationToken));
        _quality.Grades.ShouldBe(0);
    }

    private sealed class FakeToolGate : IToolGate
    {
        public string? LastProjectId { get; private set; }

        public AccessRequirement? LastRequirement { get; private set; }

        public string? LastToolName { get; private set; }

        /// <summary>When set, the gate answers this canonical id instead of echoing the argument.</summary>
        public string? Canonical { get; set; }

        public Task RequireBankAvailableAsync(string toolName, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<string> RequireAsync(string? projectId, AccessRequirement requirement, string toolName,
            CancellationToken cancellationToken)
        {
            LastProjectId = projectId;
            LastRequirement = requirement;
            LastToolName = toolName;
            return Task.FromResult(Canonical ?? projectId ?? "");
        }

        public Task<ApiEnvelope<T>> WrapAsync<T>(string? projectId, T data, CancellationToken cancellationToken) =>
            Task.FromResult(new ApiEnvelope<T>(data, new PromotionMeta(0, null)));
    }

    /// <summary>Dumb record-and-return quality spy: captures the follow-through call, nothing more.</summary>
    private sealed class CapturingQualityService : ISearchQualityService
    {
        public bool Result { get; set; } = true;

        public string? LastProjectId { get; private set; }

        public string? LastCorrelationId { get; private set; }

        public string? LastFilePath { get; private set; }

        public int? LastServedRank { get; private set; }

        public Task<int> PurgeOlderThanAsync(long nowUnixSeconds, int retentionDays,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task RecordSearchAsync(string correlationId, string query, string? scope, string? projectId,
            string kind, string sessionId, int resultCount, IReadOnlyList<string> topSourceFiles, CancellationToken ct = default,
            IReadOnlyList<RetrievalEvidence>? evidence = null,
        AiRaccoon.Core.Memory.EntryType? entryTypes = null) =>
            Task.CompletedTask;

        public Task RecordSearchSafeAsync(string correlationId, string query, string? scope, string? projectId,
            string kind, string sessionId, int resultCount, IReadOnlyList<string> topSourceFiles, CancellationToken ct = default,
            IReadOnlyList<RetrievalEvidence>? evidence = null,
        AiRaccoon.Core.Memory.EntryType? entryTypes = null) =>
            Task.CompletedTask;

        public Task<bool> RecordFollowThroughAsync(string projectId, string correlationId, string filePath, int? servedRank = null,
            CancellationToken ct = default)
        {
            LastProjectId = projectId;
            LastCorrelationId = correlationId;
            LastFilePath = filePath;
            LastServedRank = servedRank;
            return Task.FromResult(Result);
        }

        public Task<bool> RecordGradeAsync(string projectId, string correlationId, int grade, string? note,
            CancellationToken ct = default)
        {
            LastProjectId = projectId;
            LastCorrelationId = correlationId;
            Grades++;
            return Task.FromResult(Result);
        }

        public int Grades { get; private set; }

        public Task<SearchQualityMetrics> GetMetricsAsync(string? projectId, DateTimeOffset? from,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SearchQualityMetrics(0, 0, 0, 0, 0, 0, 0));
    }
}
