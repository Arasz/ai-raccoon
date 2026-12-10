using System.Globalization;
using AiRaccoon.Access;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.EventPump;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AiRaccoon.Tests.BDD;

/// <summary>
///     Shared state for the file-watcher feature scenarios — one instance per scenario. Real
///     temp dirs, a real SqliteMemoryStore and FakeTimeProvider-driven ticks; the watch stack is
///     composed exactly like DI (Dependencies.RegisterMemoryServices).
/// </summary>
public sealed class FileWatcherFeatureContext : MemoryFeatureContext
{
    public FileWatcherFeatureContext()
    {
        RepoDir = Path.Combine(DataRoot, "repo");
        Directory.CreateDirectory(RepoDir);
        ComposeStack();
    }

    /// <summary>Canonical watched directory — the feature's "/repo" maps here.</summary>
    public string RepoDir { get; }

    public IEventPump<EmbedDrainRequest> EmbedDrainPump { get; } = TestData.NewEmbedDrainPump();

    public WatchStore WatchStore { get; private set; } = null!;

    public WatchPipeline Pipeline { get; private set; } = null!;

    public WatchEventSource EventSource { get; private set; } = null!;

    public WatchCatchUp CatchUp { get; private set; } = null!;

    public WatchHostedService Hosted { get; private set; } = null!;

    public WatchService Service { get; private set; } = null!;

    public WatchTools Tools { get; private set; } = null!;

    /// <summary>Adapter-level error events collected by the event source callback (DI wires these to the logger).</summary>
    public List<WatchEventError> Errors { get; } = [];


    /// <summary>Maps a feature-file path ("/repo", "/repo/docs", "/other") to a real path under this scenario's DataRoot.</summary>
    public string MapPath(string virtualPath)
    {
        if (virtualPath == "/repo")
        {
            return RepoDir;
        }

        if (virtualPath.StartsWith("/repo/", StringComparison.Ordinal))
        {
            return Path.Combine(RepoDir, virtualPath["/repo/".Length..]);
        }

        return Path.Combine(DataRoot, virtualPath.TrimStart('/'));
    }

    /// <summary>Stops the watch machinery (watchers + metrics); the bank dir is deleted by the base Dispose.</summary>
    public void StopWatchStack()
    {
        EventSource.StopAll();
    }

    /// <summary>
    ///     "Server restart": watchers down, fresh stack over the same bank. Settings and watch
    ///     registrations persist in memory.db; the next reconcile re-watches + catch-up scans.
    /// </summary>
    public void Restart()
    {
        EventSource.StopAll();
        ComposeStack();
    }

    /// <summary>
    ///     One reconcile pass + await the catch-up scan it enqueued. Idempotent — the hosted
    ///     loop reconciles on WatchHostedService.PollInterval (10 s) in production, so extra passes are harmless; new
    ///     registrations get a watcher + initial scan exactly once.
    /// </summary>
    public async Task ReconcileOnceAsync(CancellationToken cancellationToken = default)
    {
        await Hosted.ReconcileAsync(cancellationToken);
        if (CatchUp.LastScan is { } scan)
        {
            await scan;
        }
    }

    /// <summary>One deterministic pipeline tick: advance the fake clock, drain the event channel.</summary>
    public async Task RunTickAsync(CancellationToken cancellationToken = default)
    {
        TimeProvider.Advance(WatchPipeline.TickInterval);
        await Pipeline.TickOnceAsync(cancellationToken);
    }

    /// <summary>
    ///     Bounded poll: advance 100ms fake time + one tick + a short real pause for OS event
    ///     delivery until the condition holds or the fake-time (step) budget expires. No wall clock
    ///     decides the outcome (PR #464); a blocked step ends only with the cancellation token.
    /// </summary>
    public async Task<bool> StepUntilAsync(Func<Task<bool>> condition, int maxFakeSeconds = 2,
        CancellationToken cancellationToken = default)
    {
        var fakeStart = TimeProvider.GetUtcNow();
        var steps = 0;
        while (!await condition().WaitAsync(cancellationToken))
        {
            var fakeSpent = TimeProvider.GetUtcNow() - fakeStart;
            if (fakeSpent >= TimeSpan.FromSeconds(maxFakeSeconds))
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"StepUntilAsync gave up after {steps} steps: fake-time budget expired (fake {fakeSpent.TotalSeconds:F1}s/{maxFakeSeconds}s)");
                return false;
            }

            steps++;
            TimeProvider.Advance(TimeSpan.FromMilliseconds(100));
            await Pipeline.TickOnceAsync(cancellationToken);
            await Task.Delay(FakeClockPoller.EventDeliveryPause, cancellationToken);
        }

        return true;
    }

    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(string projectId, string query,
        CancellationToken cancellationToken = default) =>
        (await Store.SearchAsync(new SearchQuery(projectId, query), cancellationToken)).Results;

    /// <summary>Writes a file (dirs created) and stamps its mtime at the current fake time.</summary>
    /// <summary>
    ///     Each write gets its own mtime, a tick apart on the frozen clock. A real filesystem never
    ///     stamps two writes at the same instant, and the digest's unchanged-file rule compares mtimes
    ///     (ADR-0168 decision 3): freezing them all equal would manufacture two different files with
    ///     identical metadata, which no metadata rule can tell apart.
    /// </summary>
    public void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path,
            TimeProvider.GetUtcNow().UtcDateTime.AddTicks(Interlocked.Increment(ref _writeTicks)));
    }

    private int _writeTicks;

    public Task SetWatchEnabledAsync(string projectId, bool enabled, CancellationToken cancellationToken = default) =>
        Store.SetSettingAsync(WatchConfigKeys.EnabledProject(projectId), enabled ? "true" : "false", cancellationToken);

    public Task SetWatchEnabledGlobalAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Store.SetSettingAsync(WatchConfigKeys.EnabledGlobal, enabled ? "true" : "false", cancellationToken);

    public Task SetWatchScopeAsync(string projectId, IEnumerable<string> paths,
        CancellationToken cancellationToken = default) =>
        Store.SetSettingAsync(IngestScopeKeys.ScopeProject(projectId), IngestScopeKeys.Serialize(paths),
            cancellationToken);

    public Task SetWatchScopeGlobalAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default) =>
        Store.SetSettingAsync(IngestScopeKeys.ScopeGlobal, IngestScopeKeys.Serialize(paths), cancellationToken);

    /// <summary>Adds one path to the global scope, keeping what is already there.</summary>
    public async Task AddWatchScopeGlobalAsync(string path, CancellationToken cancellationToken = default)
    {
        var existing = IngestScopeKeys.Parse(
            await Store.GetSettingAsync(IngestScopeKeys.ScopeGlobal, cancellationToken)) ?? [];
        await SetWatchScopeGlobalAsync(existing.Append(path).Distinct(IngestPath.PathComparer), cancellationToken);
    }

    public Task SetConcurrencyGlobalAsync(int value, CancellationToken cancellationToken = default) =>
        Store.SetSettingAsync(WatchConfigKeys.ConcurrencyGlobal, value.ToString(CultureInfo.InvariantCulture),
            cancellationToken);

    public Task SetAccessTierAsync(string projectId, string tier, CancellationToken cancellationToken = default) =>
        Store.SetSettingAsync(AccessModePolicy.ProjectSettingKey(projectId), tier, cancellationToken);

    /// <summary>Resolved watch config for a project (project entry wins over global, exactly like WatchService).</summary>
    public async Task<WatchConfig> ResolveConfigAsync(string projectId, CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in new[]
                 {
                     WatchConfigKeys.EnabledProject(projectId), WatchConfigKeys.EnabledGlobal,
                     IngestScopeKeys.ScopeProject(projectId), IngestScopeKeys.ScopeGlobal,
                     WatchConfigKeys.ConcurrencyProject(projectId), WatchConfigKeys.ConcurrencyGlobal
                 })
        {
            values[key] = await Store.GetSettingAsync(key, cancellationToken);
        }

        return WatchConfig.Resolve(projectId, key => values.GetValueOrDefault(key));
    }

    private void ComposeStack()
    {
        WatchStore = new WatchStore(Factory, TestData.SharedScope);
        var scanGuard = new WatchScanGuard();
        WatchCatchUp? catchUp = null;
        Pipeline = new WatchPipeline(new WatchScheduler(),
            new WatchDigestExecutor(Store, WatchStore, TimeProvider,
                TestIgnoreRules.Create(), new Lazy<IWatchScanInitiator>(() => catchUp!), EmbedDrainPump,
                new SqliteProjectIdsMigrationGate(Factory), TestData.RealFileTypeMatcher(), new CodeFileTypeMatcher(), TestData.SharedScope),
            new WatchRetryPolicy(), scanGuard, Store, TimeProvider,
            NullLogger<WatchPipeline>.Instance);
        EventSource = new WatchEventSource(Pipeline.Enqueue, Errors.Add, NullLogger<WatchEventSource>.Instance);
        CatchUp = catchUp = new WatchCatchUp(Pipeline, WatchStore, scanGuard,
            new SqliteWatchScanLease(Factory, TimeProvider), TimeProvider, NullLogger<WatchCatchUp>.Instance,
            TestIgnoreRules.Create(), new IndexableFileWalk());
        var reconcileSignal = new WatchReconcileSignal();
        Hosted = new WatchHostedService(Store, WatchStore, Pipeline, EventSource, CatchUp, TimeProvider,
            TestTelemetry.None, NullLogger<WatchHostedService>.Instance, reconcileSignal);
        Service = new WatchService(WatchStore, Store, Pipeline, TimeProvider, new WatchOverlapResolver(),
            new SqliteProjectIdsMigrationGate(Factory), reconcileSignal);
        Tools = new WatchTools(Service, new ToolGate(new MemoryAccessGuard(Store), new FakePromotionQueue(), new NeverMigratingStore(), new AllowingRegistrationGuard(), TestData.ScopeCheck));
    }
}
