using AiRaccoon.Core.Metrics;
using System.Text.Json;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.SearchQuality;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tools;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     get_statistics section=engine stays thin: gate check, service call, envelope wrap — nothing else
///     (ADR-0065, mcp-thin; docs/plans/2026-08-15-performance-metrics-implementation.md, WP6). A
///     fake IToolGate/IMetricsReportService keeps this a true unit test of the mapping, not a
///     re-test of ToolGate's own access-mode resolution (already covered elsewhere).
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class StatisticsToolsTests
{
    private readonly FakeToolGate _gate = new();
    private readonly FakeMetricsReportService _reportService = new();
    private readonly StatisticsTools _tools;

    public StatisticsToolsTests()
    {
        _tools = new StatisticsTools(new FakeMemoryStore(), _reportService, Substitute.For<ISearchQualityService>(), _gate);
    }

    [Fact]
    public async Task Performance_RequiresReadAccess_ForTheCallingProject()
    {
        await _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine, cancellationToken: TestContext.Current.CancellationToken);

        _gate.LastProjectId.ShouldBe("acme");
        _gate.LastRequirement.ShouldBe(AccessRequirement.Read);
        _gate.LastToolName.ShouldBe("get_statistics");
    }

    [Fact]
    public async Task Performance_PassesTheDerivedToolInventory_ToTheService()
    {
        await _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine, cancellationToken: TestContext.Current.CancellationToken);

        _reportService.LastToolNames.ShouldBe(McpToolInventory.Names());
    }

    [Fact]
    public async Task Performance_NoWindowOrBucket_PassesNullsThrough()
    {
        await _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine, cancellationToken: TestContext.Current.CancellationToken);

        _reportService.LastWindow.ShouldBeNull();
        _reportService.LastBucket.ShouldBeNull();
    }

    [Fact]
    public async Task Performance_WindowAndBucketMinutes_ConvertToTimeSpans()
    {
        await _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine, windowMinutes: 60, bucketMinutes: 5,
            cancellationToken: TestContext.Current.CancellationToken);

        _reportService.LastWindow.ShouldBe(TimeSpan.FromMinutes(60));
        _reportService.LastBucket.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Performance_WrapsTheReportInTheEnvelope()
    {
        var result = await _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine, cancellationToken: TestContext.Current.CancellationToken);

        result.Data!.Engine.ShouldBe(_reportService.ReportToReturn);
    }

    /// <summary>
    ///     AC1: an agent calling get_engine_statistics gets JSON, not prose. A report with an empty
    ///     Series list would make this assertion pass vacuously (0 == 0) regardless of whether the
    ///     tool actually serialised anything, so the fake here returns a non-empty series.
    /// </summary>
    [Fact]
    public async Task Performance_ResponseParsesAsJson_AndCarriesASeriesPerTool()
    {
        _reportService.ReportToReturn = new PerformanceReport(DateTimeOffset.UtcNow, TimeSpan.FromHours(3),
            TimeSpan.FromMinutes(1), 180, [new ToolPerformanceSeries("add_memory", 0, null, null, null, null, null, [])]);

        var result = await _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine, cancellationToken: TestContext.Current.CancellationToken);

        var json = JsonSerializer.Serialize(result);
        using var parsed = JsonDocument.Parse(json);

        // Plain JsonSerializer.Serialize (no options) uses the record's own PascalCase property
        // names, not the SDK wire's camelCase (McpToolContractTests exercises that path instead).
        parsed.RootElement.GetProperty("Data").GetProperty("Engine").GetProperty("Series").GetArrayLength()
            .ShouldBe(_reportService.ReportToReturn.Series.Count);
        parsed.RootElement.GetProperty("Data").GetProperty("Engine").GetProperty("Series")[0].GetProperty("Tool").GetString()
            .ShouldBe("add_memory");
    }

    private sealed class FakeToolGate : IToolGate
    {
        public string? LastProjectId { get; private set; }
        public AccessRequirement? LastRequirement { get; private set; }
        public string? LastToolName { get; private set; }

        public Task RequireBankAvailableAsync(string toolName, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<string> RequireAsync(string? projectId, AccessRequirement requirement, string toolName,
            CancellationToken cancellationToken)
        {
            LastProjectId = projectId;
            LastRequirement = requirement;
            LastToolName = toolName;
            return Task.FromResult(projectId ?? "");
        }

        public Task<ApiEnvelope<T>> WrapAsync<T>(string? projectId, T data, CancellationToken cancellationToken) =>
            Task.FromResult(new ApiEnvelope<T>(data, new PromotionMeta(0, null)));
    }

    private sealed class FakeMetricsReportService : IMetricsReportService
    {
        public IReadOnlyList<string>? LastToolNames { get; private set; }
        public TimeSpan? LastWindow { get; private set; }
        public TimeSpan? LastBucket { get; private set; }

        public PerformanceReport ReportToReturn { get; set; } =
            new(DateTimeOffset.UtcNow, TimeSpan.FromHours(3), TimeSpan.FromMinutes(1), 180, []);

        public Task<PerformanceReport> GetReportAsync(string projectId, IReadOnlyList<string> toolNames,
            TimeSpan? window, TimeSpan? bucket, CancellationToken cancellationToken = default)
        {
            LastToolNames = toolNames;
            LastWindow = window;
            LastBucket = bucket;
            return Task.FromResult(ReportToReturn);
        }
    }

    [Theory]
    [InlineData(StatisticsTools.StatisticsSection.Store)]
    [InlineData(StatisticsTools.StatisticsSection.Quality)]
    public async Task EngineParameters_OnAnotherSection_AreRefused(StatisticsTools.StatisticsSection section)
    {
        await Should.ThrowAsync<ArgumentException>(() => _tools.GetStatistics("acme", section, windowMinutes: 5,
            cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task From_OnTheEngineSection_IsRefused()
    {
        await Should.ThrowAsync<ArgumentException>(() => _tools.GetStatistics("acme", StatisticsTools.StatisticsSection.Engine,
            from: DateTimeOffset.UnixEpoch, cancellationToken: TestContext.Current.CancellationToken));
    }
}
