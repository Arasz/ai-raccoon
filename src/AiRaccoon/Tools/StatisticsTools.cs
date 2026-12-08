using System.ComponentModel;
using System.Text.Json.Serialization;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.SearchQuality;
using JetBrains.Annotations;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tool over the three read-only statistics sources: the store, the engine's self-metrics and search quality.</summary>
public sealed class StatisticsTools(
    IMemoryStore store,
    IMetricsReportService reportService,
    ISearchQualityService qualityService,
    IToolGate gate)
{
    [McpServerTool(Name = ToolNames.GetStatistics, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description(
        "Reads one statistics section and returns it under the member of the same name. " +
        "store: entry count, pending (not yet embedded) count and the committed context labels. " +
        "engine: per-tool and per-query-phase latency (count, p50/p95/p99, min, max) with a bucketed time series; defaults to the last 180 minutes in 1-minute buckets, and a tool or phase never recorded appears at count 0. " +
        "quality: aggregate search quality (searches, follow-through, grades, coverage) from record_usage, since 'from' (default 7 days ago). " +
        "A parameter that belongs to another section is refused with invalid-argument.")]
    public async Task<ApiEnvelope<StatisticsResult>> GetStatistics(
        [Description(ToolText.ProjectId)] string? projectId = null,
        [Description("Which section to read: store (default), engine or quality.")]
        StatisticsSection section = StatisticsSection.Store,
        [Description("engine only: window size in minutes; defaults to 180.")]
        int? windowMinutes = null,
        [Description("engine only: bucket size in minutes; defaults to 1 and is clamped to the window.")]
        int? bucketMinutes = null,
        [Description("quality only: window start as an absolute ISO 8601 date-time; defaults to 7 days before now.")]
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        RefuseForeignParameters(section, windowMinutes, bucketMinutes, from);
        return section switch
        {
            StatisticsSection.Engine => await EngineAsync(projectId, windowMinutes, bucketMinutes, cancellationToken),
            StatisticsSection.Quality => await QualityAsync(projectId, from, cancellationToken),
            _ => await StoreAsync(projectId, cancellationToken)
        };
    }

    private static void RefuseForeignParameters(StatisticsSection section, int? windowMinutes, int? bucketMinutes, DateTimeOffset? from)
    {
        if (section != StatisticsSection.Engine && (windowMinutes is not null || bucketMinutes is not null))
        {
            throw new ArgumentException("windowMinutes and bucketMinutes apply to section=engine only.");
        }

        if (section != StatisticsSection.Quality && from is not null)
        {
            throw new ArgumentException("from applies to section=quality only.");
        }
    }

    private async Task<ApiEnvelope<StatisticsResult>> StoreAsync(string? projectId, CancellationToken cancellationToken)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetStatistics, cancellationToken);
        var stats = await store.GetStatsAsync(canonical, cancellationToken);
        var result = new StatisticsResult(Store: new StoreStatistics(stats.EntryCount, stats.PendingCount, stats.Contexts));
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    private async Task<ApiEnvelope<StatisticsResult>> EngineAsync(string? projectId, int? windowMinutes, int? bucketMinutes,
        CancellationToken cancellationToken)
    {
        var canonical = MetricsConfigKeys.SelfMetricsProjectId;
        if (string.Equals(projectId, MetricsConfigKeys.SelfMetricsProjectId, StringComparison.Ordinal))
        {
            // The server's own metrics sentinel is no registered project; it still meets the
            // migration lock (ADR-0076).
            await gate.RequireBankAvailableAsync(ToolNames.GetStatistics, cancellationToken);
        }
        else
        {
            canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetStatistics, cancellationToken);
        }

        var report = await reportService.GetReportAsync(canonical, McpToolInventory.Names(),
            windowMinutes is { } w ? TimeSpan.FromMinutes(w) : null,
            bucketMinutes is { } b ? TimeSpan.FromMinutes(b) : null,
            cancellationToken);
        return await gate.WrapAsync(canonical, new StatisticsResult(Engine: report), cancellationToken);
    }

    private async Task<ApiEnvelope<StatisticsResult>> QualityAsync(string? projectId, DateTimeOffset? from, CancellationToken cancellationToken)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetStatistics, cancellationToken);
        var metrics = await qualityService.GetMetricsAsync(canonical, from, cancellationToken);
        return await gate.WrapAsync(canonical, new StatisticsResult(Quality: metrics), cancellationToken);
    }

    /// <summary>The sections get_statistics reads.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<StatisticsSection>))]
    public enum StatisticsSection
    {
        [JsonStringEnumMemberName("store")] Store,
        [JsonStringEnumMemberName("engine")] Engine,
        [JsonStringEnumMemberName("quality")] Quality
    }

    /// <summary>One section's statistics; only the member for the requested section is present.</summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record StatisticsResult(
        [property: Description("Present for section=store.")] StoreStatistics? Store = null,
        [property: Description("Present for section=engine.")] PerformanceReport? Engine = null,
        [property: Description("Present for section=quality.")] SearchQualityMetrics? Quality = null);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record StoreStatistics(
        [property: Description("Committed entries in the project.")] int Entries,
        [property: Description("Entries written without an embedding yet; the background job embeds them.")] int Pending,
        [property: Description("Committed context labels in use; delete_memory and query's contextLabel take these.")] IReadOnlyList<string> Contexts);
}
