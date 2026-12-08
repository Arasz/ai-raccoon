using System.Text.Json;
using System.Text.Json.Nodes;
using AiRaccoon.Core.Decisions;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Filtering;
using AiRaccoon.Core.Projects;
using AiRaccoon.Core.Watch;
using AiRaccoon.Decisions;
using AiRaccoon.Decisions.Client;
using CommunityToolkit.Diagnostics;
using AiRaccoon.Sharing;

namespace AiRaccoon.Settings;

/// <summary>
///     Defers acquiring the settings backend (probe-and-start via <c>BackendLauncher</c>, ADR-0075
///     §5.1) until the first settings call, so a command bound to this store but that never calls
///     it — <c>serve</c> above all, whose own composition root ignores this one entirely — never
///     probes or auto-starts anything. The acquire result is cached for the lifetime of this
///     instance; a failed acquire is not cached and is retried on the next call.
/// </summary>
internal sealed class LazyServerSettingsStore : ISettingsStore, IModelMigrationStore, ICodeEngineStore, IRepairStore,
    IPromotionQueuePruneStore, IMaintenanceStatsStore, INoiseSummaryStore, IWatchRegisteredStore, IProjectDirectory, IWatchControl, IDecisionClient, IPromotionCandidates
{
    private readonly Func<CancellationToken, Task<ISettingsStore>> _acquire;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ISettingsStore? _inner;

    public LazyServerSettingsStore(Func<CancellationToken, Task<ISettingsStore>> acquire)
    {
        Guard.IsNotNull(acquire);
        _acquire = acquire;
    }

    /// <inheritdoc />
    public async Task<EmbeddingConfig> ActivateCodeEngineAsync(string directory,
        CancellationToken cancellationToken = default) =>
        await AsCodeEngineStore(await InnerAsync(cancellationToken))
            .ActivateCodeEngineAsync(directory, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> RegisterTaskAsync(string projectId, RegisterTaskRequest request, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).RegisterTaskAsync(projectId, request, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> ExportAsync(string projectId, DecisionTaskSelector? selector, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).ExportAsync(projectId, selector, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> PreviewAsync(string projectId, DecisionPreviewOptions options, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).PreviewAsync(projectId, options, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> RecordAsync(string projectId, JsonObject body, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).RecordAsync(projectId, body, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> GetAsync(string projectId, string decisionId, bool includeHistory, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).GetAsync(projectId, decisionId, includeHistory, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> QueryAsync(string projectId, DecisionQuery query, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).QueryAsync(projectId, query, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> ImportPreviewAsync(string projectId, byte[] source, byte[] mapping, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).ImportPreviewAsync(projectId, source, mapping, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonDocument> ImportApplyAsync(string projectId, ImportApplyRequest request, CancellationToken cancellationToken = default) =>
        await AsDecisionClient(await InnerAsync(cancellationToken)).ImportApplyAsync(projectId, request, cancellationToken);

    /// <inheritdoc />
    public async Task<BankStats> GetStatsAsync(CancellationToken cancellationToken = default) => await AsMaintenanceStatsStore(await InnerAsync(cancellationToken)).GetStatsAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<EmbeddingConfig> StartModelMigrationAsync(string provider, string? model, string? baseUrl,
        CancellationToken cancellationToken = default) =>
        await AsMigrationStore(await InnerAsync(cancellationToken))
            .StartModelMigrationAsync(provider, model, baseUrl, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> HasOpenModelMigrationAsync(CancellationToken cancellationToken = default) =>
        await AsMigrationStore(await InnerAsync(cancellationToken)).HasOpenModelMigrationAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<NoiseEntrySummary> SummarizeAsync(CancellationToken cancellationToken = default) =>
        await AsNoiseSummaryStore(await InnerAsync(cancellationToken)).SummarizeAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<ProjectRegistration> RegisterAsync(string projectId, string? name, CancellationToken cancellationToken = default) =>
        await AsProjectDirectory(await InnerAsync(cancellationToken)).RegisterAsync(projectId, name, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FindByNameAsync(string name, CancellationToken cancellationToken = default) =>
        await AsProjectDirectory(await InnerAsync(cancellationToken)).FindByNameAsync(name, cancellationToken);

    /// <inheritdoc />
    public async Task<ProjectIdCheck> CheckAsync(string projectId, CancellationToken cancellationToken = default) =>
        await AsProjectDirectory(await InnerAsync(cancellationToken)).CheckAsync(projectId, cancellationToken);

    /// <inheritdoc />
    public async Task<PromotionQueueOrphanReport> ReportPruneOrphansAsync(CancellationToken cancellationToken = default) =>
        await AsPruneStore(await InnerAsync(cancellationToken)).ReportPruneOrphansAsync(cancellationToken);

    /// <inheritdoc />
    public async Task RequestPruneOrphansAsync(CancellationToken cancellationToken = default) => await AsPruneStore(await InnerAsync(cancellationToken)).RequestPruneOrphansAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<ReingestRepairReport> ReportReingestAsync(CancellationToken cancellationToken = default) =>
        await AsRepairStore(await InnerAsync(cancellationToken)).ReportReingestAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<ChunkIndexRepairReport> ReportChunkIndexAsync(CancellationToken cancellationToken = default) =>
        await AsRepairStore(await InnerAsync(cancellationToken)).ReportChunkIndexAsync(cancellationToken);

    public async Task<ProjectIdCensusReport> ReportProjectIdsAsync(CancellationToken cancellationToken = default) =>
        await AsRepairStore(await InnerAsync(cancellationToken)).ReportProjectIdsAsync(cancellationToken);

    /// <inheritdoc />
    public async Task RequestRepairAsync(RepairKind kind, CancellationToken cancellationToken = default, string? projectIdsMapJson = null) =>
        await AsRepairStore(await InnerAsync(cancellationToken)).RequestRepairAsync(kind, cancellationToken, projectIdsMapJson);

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default) => await (await InnerAsync(cancellationToken)).GetSettingAsync(key, cancellationToken);

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default) =>
        await (await InnerAsync(cancellationToken)).SetSettingAsync(key, value, cancellationToken);

    public async Task<IReadOnlyDictionary<string, string>> GetSettingsByPrefixAsync(string prefix,
        CancellationToken cancellationToken = default) =>
        await (await InnerAsync(cancellationToken)).GetSettingsByPrefixAsync(prefix, cancellationToken);

    public async Task DeleteSettingAsync(string key, CancellationToken cancellationToken = default) => await (await InnerAsync(cancellationToken)).DeleteSettingAsync(key, cancellationToken);

    /// <inheritdoc />
    public async Task<WatchAddResponse> AddAsync(string projectId, string path, CancellationToken cancellationToken = default) =>
        await AsWatchControl(await InnerAsync(cancellationToken)).AddAsync(projectId, path, cancellationToken);

    /// <inheritdoc />
    public async Task<WatchRemoveResponse> RemoveAsync(string projectId, string path, CancellationToken cancellationToken = default) =>
        await AsWatchControl(await InnerAsync(cancellationToken)).RemoveAsync(projectId, path, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<WatchStatus>> StatusAsync(string? projectId, CancellationToken cancellationToken = default) =>
        await AsWatchControl(await InnerAsync(cancellationToken)).StatusAsync(projectId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<WatchRegistration>> ListWatchesAsync(CancellationToken cancellationToken = default) =>
        await AsWatchRegisteredStore(await InnerAsync(cancellationToken)).ListWatchesAsync(cancellationToken);

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the decision routes.</summary>
    private static IDecisionClient AsDecisionClient(ISettingsStore store) =>
        store as IDecisionClient ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support decision requests");

    /// <summary>
    ///     Every store the acquire function can resolve to in production (<see cref="ServerSettingsStore" />)
    ///     implements both interfaces over the same connection; a cast failure here means a caller
    ///     built this with a settings-only fake and reached a model-migration method anyway.
    /// </summary>
    private static IModelMigrationStore AsMigrationStore(ISettingsStore store) =>
        store as IModelMigrationStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support model migration");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the code-engine-activation capability.</summary>
    private static ICodeEngineStore AsCodeEngineStore(ISettingsStore store) =>
        store as ICodeEngineStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support code engine activation");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the repair capability.</summary>
    private static IRepairStore AsRepairStore(ISettingsStore store) =>
        store as IRepairStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support repair requests");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the promotion-queue-prune capability.</summary>
    private static IPromotionQueuePruneStore AsPruneStore(ISettingsStore store) =>
        store as IPromotionQueuePruneStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support promotion-queue prune requests");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the maintenance-stats capability.</summary>
    private static IMaintenanceStatsStore AsMaintenanceStatsStore(ISettingsStore store) =>
        store as IMaintenanceStatsStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support maintenance stats");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the noise-summary capability.</summary>
    private static INoiseSummaryStore AsNoiseSummaryStore(ISettingsStore store) =>
        store as INoiseSummaryStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support noise summary");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the watch-registered capability.</summary>
    private static IWatchRegisteredStore AsWatchRegisteredStore(ISettingsStore store) =>
        store as IWatchRegisteredStore ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support watch-registered listing");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for the project directory.</summary>
    private static IProjectDirectory AsProjectDirectory(ISettingsStore store) =>
        store as IProjectDirectory ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support the project directory");

    /// <summary>Same reasoning as <see cref="AsMigrationStore" />, for watch registration.</summary>
    /// <inheritdoc />
    public async Task<PromotionCandidateList> ListAsync(string? projectId, int limit, bool includeFullValue, bool allProjects,
        CancellationToken ct = default) =>
        await AsCandidates(await InnerAsync(ct)).ListAsync(projectId, limit, includeFullValue, allProjects, ct);

    /// <inheritdoc />
    public async Task<PromotionRejectResult> RejectAsync(string projectId, string? hash, CancellationToken ct = default) =>
        await AsCandidates(await InnerAsync(ct)).RejectAsync(projectId, hash, ct);

    private static IPromotionCandidates AsCandidates(ISettingsStore store) =>
        store as IPromotionCandidates ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not serve the sharing candidates");

    private static IWatchControl AsWatchControl(ISettingsStore store) =>
        store as IWatchControl ?? throw new NotSupportedException(
            $"ai-raccoon: {store.GetType().Name} does not support watch registration");

    private async Task<ISettingsStore> InnerAsync(CancellationToken cancellationToken)
    {
        if (_inner is { } acquired)
        {
            return acquired;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _inner ??= await _acquire(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
