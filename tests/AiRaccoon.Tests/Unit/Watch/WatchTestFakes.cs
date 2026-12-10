using AiRaccoon.Core.EventPump;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Projects;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AiRaccoon.Tests.Unit.Watch;

/// <summary>
///     Shared fakes + stack for the watch pipeline unit tests (docs/plans/file-watcher-implementation.md
///     Section S4). No real SQLite, no FileSystemWatcher.
/// </summary>
internal sealed class WatchTestStack
{
    public static readonly DateTimeOffset FixedNow = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    public WatchTestStack(IProjectIdsMigrationGate? migrationGate = null, IFileContentReader? contentReader = null)
    {
        // The real store keeps the fingerprint inside the replace transaction; the fakes are wired
        // together here so the same re-check/write happens against the fake watch store.
        Memory.ReadFingerprint = Store.PeekFingerprint;
        Memory.WriteFingerprint = (projectId, path, hash) =>
            Store.SetFingerprint(projectId, path, hash, Time.GetUtcNow().ToUnixTimeSeconds());
        var scanInitiatorLazy = new Lazy<IWatchScanInitiator>(() => ScanInitiator);
        Executor = new WatchDigestExecutor(Memory, Memory, Store, Time, IgnoreRules, scanInitiatorLazy, EmbedDrainPump,
            migrationGate ?? new NeverMigratedGate(), TestData.RealFileTypeMatcher(), new CodeFileTypeMatcher(), TestData.SharedScope,
            contentReader);
        Pipeline = new WatchPipeline(
            new WatchScheduler(), Executor, RetryPolicy, ScanGuard,
            Memory, Time, NullLogger<WatchPipeline>.Instance);
        Service = new WatchService(Store, Memory, Pipeline, Time, OverlapResolver,
            migrationGate ?? new NeverMigratedGate(), Signal);
    }

    public WatchReconcileSignal Signal { get; } = new();

    public FakeTimeProvider Time { get; } = new(FixedNow);

    public FakeWatchMemoryStore Memory { get; } = new();

    public FakeWatchStore Store { get; } = new();

    public WatchScanGuard ScanGuard { get; } = new();

    public WatchRetryPolicy RetryPolicy { get; } = new();

    public FakeWatchScanLease ScanLease { get; } = new();

    public FakeIgnoreRulesProvider IgnoreRules { get; } = new();

    public FakeWatchScanInitiator ScanInitiator { get; } = new();

    public IWatchOverlapResolver OverlapResolver { get; } = new WatchOverlapResolver();

    public IEventPump<EmbedDrainRequest> EmbedDrainPump { get; } = TestData.NewEmbedDrainPump();

    public WatchDigestExecutor Executor { get; }

    public WatchPipeline Pipeline { get; }

    public WatchService Service { get; }

    public void Enable(string projectId = "acme") => Memory.Settings[WatchConfigKeys.EnabledProject(projectId)] = "true";

    public void AllowScope(string path, string projectId = "acme") => Memory.Settings[IngestScopeKeys.ScopeProject(projectId)] = IngestScopeKeys.Serialize([path]);
}

/// <summary>Unique disposable temp directory for digest tests (files must exist on disk for the executor).</summary>
internal sealed class TempDir : IDisposable
{
    private TempDir(string root)
    {
        Path = System.IO.Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
        }
    }

    public static TempDir New(string name) => new(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ai-raccoon-watch-tests", name));

    public string File(string name) => System.IO.Path.Combine(Path, name);
}

/// <summary>In-memory IWatchStore: watches + per-file fingerprints, with call counters.</summary>
internal sealed class FakeWatchStore : IWatchStore, IWatchRegisteredStore
{
    public Dictionary<WatchKey, (long CreatedAt, long LastChangeTs)> Watches { get; } = [];

    public Dictionary<string, (string Hash, long UpdatedAt)> FileHashes { get; } = [with(StringComparer.Ordinal)];

    public int AddWatchCalls { get; private set; }

    public int RemoveWatchCalls { get; private set; }

    public int UpdateLastChangeCalls { get; private set; }

    public int UpsertFileHashCalls { get; private set; }

    public int ListFilesCalls { get; private set; }

    /// <summary>Tokens passed to each ListFilesAsync call, in call order (asserts cancellation threading).</summary>
    public List<CancellationToken> ListFilesTokens { get; } = [];

    /// <summary>Runs before ListFilesAsync returns — gate to hold a scan open inside ReconcileMissingAsync.</summary>
    public Func<Task>? OnListFiles { get; set; }

    /// <summary>Fails the whole reconcile pass — the loop's own failure path.</summary>
    public Exception? ListWatchesError { get; set; }

    /// <summary>The fake has no transaction to fail mid-way, and no real SQLite lock to serialize
    /// concurrent callers on; the real store's atomicity/TOCTOU-closure is proven against SQLite
    /// (WatchPruningTests), not this in-memory fake.</summary>
    public int ResolveAndAddCalls { get; private set; }

    /// <summary>Runs as a fingerprint is read — lets a test delete the file between the digest's read and its replace.</summary>
    public Action<string>? OnGetFileHash { get; set; }

    /// <summary>File sizes the digest recorded, by the same key as <see cref="FileHashes" />.</summary>
    public Dictionary<string, long> FileSizes { get; } = [with(StringComparer.Ordinal)];

    /// <summary>The file's own mtime as the digest recorded it (ADR-0168 decision 3).</summary>
    public Dictionary<string, long> FileMtimes { get; } = [with(StringComparer.Ordinal)];

    public Task AddWatchAsync(string projectId, string path, long createdAt, long lastChangeTs,
        CancellationToken cancellationToken = default)
    {
        Watches.TryAdd(new WatchKey(projectId, path), (createdAt, lastChangeTs));
        AddWatchCalls++;
        return Task.CompletedTask;
    }

    /// <summary>Mirrors the real cascade delete: fingerprints at or under the watch path die with it.</summary>
    public Task<bool> RemoveWatchAsync(string projectId, string path, CancellationToken cancellationToken = default)
    {
        var existed = Watches.Remove(new WatchKey(projectId, path));
        foreach (var key in FileHashes.Keys
                     .Where(k => k.StartsWith($"{projectId}\0", StringComparison.Ordinal) &&
                                 IngestPath.IsWithinScope(k[(projectId.Length + 1)..], path))
                     .ToArray())
        {
            FileHashes.Remove(key);
        }

        RemoveWatchCalls++;
        return Task.FromResult(existed);
    }

    public async Task<WatchOverlapDecision> ResolveAndAddAsync(string projectId, WatchOverlapCandidate candidate,
        IWatchOverlapResolver overlapResolver, CancellationToken cancellationToken = default)
    {
        ResolveAndAddCalls++;
        var existing = Watches
            .Where(w => w.Key.ProjectId == projectId)
            .Select(static w => new WatchOverlapCandidate(w.Key.Path, w.Value.CreatedAt))
            .ToArray();
        var decision = overlapResolver.Resolve(existing, candidate);

        if (decision.Outcome != WatchOverlapOutcome.Accepted)
        {
            return decision;
        }

        foreach (var pruned in decision.Pruned)
        {
            await RemoveWatchAsync(projectId, pruned.Path, cancellationToken);
        }

        await AddWatchAsync(projectId, candidate.Path, candidate.CreatedAt, 0, cancellationToken);

        return decision;
    }

    public Task<IReadOnlyList<WatchRegistration>> ListWatchesAsync(CancellationToken cancellationToken = default) =>
        ListWatchesError is not null
            ? throw ListWatchesError
            : Task.FromResult<IReadOnlyList<WatchRegistration>>(
                [.. Watches.Select(static w => new WatchRegistration(w.Key.ProjectId, w.Key.Path, w.Value.CreatedAt, w.Value.LastChangeTs))]);

    public Task UpdateLastChangeAsync(string projectId, string path, long lastChangeTs,
        CancellationToken cancellationToken = default)
    {
        UpdateLastChangeCalls++;
        if (Watches.TryGetValue(new WatchKey(projectId, path), out var watch))
        {
            Watches[new WatchKey(projectId, path)] = (watch.CreatedAt, lastChangeTs);
        }

        return Task.CompletedTask;
    }

    public Task<string?> GetFileHashAsync(string projectId, string path, CancellationToken cancellationToken = default)
    {
        OnGetFileHash?.Invoke(path);
        return Task.FromResult(FileHashes.TryGetValue(Key(projectId, path), out var file) ? file.Hash : null);
    }

    public Task<bool> HasFingerprintAtOrUnderAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        var prefix = $"{projectId}\0";
        return Task.FromResult(FileHashes.Keys.Any(k =>
            k.StartsWith(prefix, StringComparison.Ordinal) &&
            IngestPath.IsWithinScope(k[prefix.Length..], path)));
    }

    public Task UpsertFileHashAsync(string projectId, string path, string fileHash, long updatedAt,
        CancellationToken cancellationToken = default)
    {
        SetFingerprint(projectId, path, fileHash, updatedAt);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(string projectId,
        CancellationToken cancellationToken = default)
    {
        ListFilesCalls++;
        ListFilesTokens.Add(cancellationToken);
        if (OnListFiles is not null)
        {
            await OnListFiles();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var prefix = $"{projectId}\0";
        return
        [
            .. FileHashes.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Select(k => k[(projectId.Length + 1)..])
        ];
    }

    public Task<IReadOnlyDictionary<string, WatchFileStamp>> ListFileStampsAsync(string projectId,
        CancellationToken cancellationToken = default)
    {
        ListFilesCalls++;
        var prefix = $"{projectId}\0";
        return Task.FromResult<IReadOnlyDictionary<string, WatchFileStamp>>(FileHashes
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key[prefix.Length..],
                kv => new WatchFileStamp(kv.Value.UpdatedAt, FileSizes.TryGetValue(kv.Key, out var size) ? size : null,
                    kv.Value.Hash.StartsWith(MemorySql.SkippedFileHashPrefix, StringComparison.Ordinal)),
                IngestPath.PathComparer));
    }

    public Task SetFileStampAsync(string projectId, string path, long? size, long? mtime,
        CancellationToken cancellationToken = default)
    {
        if (!FileHashes.ContainsKey(Key(projectId, path)))
        {
            return Task.CompletedTask;
        }

        // The real statement assigns both columns, so null clears them rather than keeping the last
        // value: a fake that kept it would let a test see a skip production would not take.
        if (size is { } length)
        {
            FileSizes[Key(projectId, path)] = length;
        }
        else
        {
            FileSizes.Remove(Key(projectId, path));
        }

        if (mtime is { } stamp)
        {
            FileMtimes[Key(projectId, path)] = stamp;
        }
        else
        {
            FileMtimes.Remove(Key(projectId, path));
        }

        return Task.CompletedTask;
    }

    public Task<WatchFileFingerprint?> GetFileFingerprintAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        // Both reads mean "the digest is asking the bank", so a test hook that races the digest
        // (deleting the file mid-flight) fires for either one.
        OnGetFileHash?.Invoke(path);
        var key = Key(projectId, path);
        if (!FileHashes.TryGetValue(key, out var file))
        {
            return Task.FromResult<WatchFileFingerprint?>(null);
        }

        return Task.FromResult<WatchFileFingerprint?>(new WatchFileFingerprint(file.Hash, file.UpdatedAt,
            FileSizes.TryGetValue(key, out var size) ? size : null,
            FileMtimes.TryGetValue(key, out var mtime) ? mtime : null));
    }

    /// <summary>Drops the recorded size and mtime under the watch, as a full re-scan does.</summary>
    public Task InvalidateFileStampsAsync(string projectId, string watchPath,
        CancellationToken cancellationToken = default)
    {
        var prefix = $"{projectId}\0";
        foreach (var key in FileSizes.Keys.Where(k => UnderWatch(k, prefix, watchPath)).ToList())
        {
            FileSizes.Remove(key);
        }

        foreach (var key in FileMtimes.Keys.Where(k => UnderWatch(k, prefix, watchPath)).ToList())
        {
            FileMtimes.Remove(key);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    ///     One watch, not the whole project: production clears the watch's own row and its descendants,
    ///     so invalidating one watch leaves a sibling watch's stamps alone.
    /// </summary>
    private static bool UnderWatch(string key, string prefix, string watchPath) =>
        key.StartsWith(prefix, StringComparison.Ordinal) &&
        IngestPath.IsWithinScope(key[prefix.Length..], watchPath);

    /// <summary>Number of conditional touches the unchanged path made, for the ADR-0168 decision 3 tests.</summary>
    public int TouchCalls { get; private set; }

    /// <summary>False makes the next conditional touch find the row moved, as a concurrent writer would.</summary>
    public bool TouchSucceeds { get; set; } = true;

    public Task<bool> TouchFileStampAsync(string projectId, string path, string fileHash, long size, long mtime,
        long updatedAt, CancellationToken cancellationToken = default)
    {
        TouchCalls++;
        return Task.FromResult(TouchSucceeds);
    }

    /// <summary>Number of hash-guarded stamps the post-read skip made.</summary>
    public int StampCalls { get; private set; }

    /// <summary>False makes the next hash-guarded stamp find the row replaced, as a concurrent writer would.</summary>
    public bool StampSucceeds { get; set; } = true;

    public Task<bool> StampFileIfHashAsync(string projectId, string path, string fileHash, long size, long mtime,
        long updatedAt, CancellationToken cancellationToken = default)
    {
        StampCalls++;
        var key = Key(projectId, path);
        if (!StampSucceeds || !FileHashes.TryGetValue(key, out var file) ||
            !string.Equals(file.Hash, fileHash, StringComparison.Ordinal))
        {
            // The real statement matches on the hash, so a row that moved writes nothing at all.
            return Task.FromResult(false);
        }

        FileSizes[key] = size;
        FileMtimes[key] = mtime;
        return Task.FromResult(true);
    }

    /// <summary>Records the mtime a previous digest stored, for the metadata pre-check's tests.</summary>
    public void RecordMtime(string projectId, string path, long mtime) => FileMtimes[Key(projectId, path)] = mtime;

    /// <summary>Records the size a previous digest stored, for the metadata pre-check's tests.</summary>
    public void RecordSize(string projectId, string path, long size) => FileSizes[Key(projectId, path)] = size;

    /// <summary>Synchronous fingerprint read/write — the fake memory store's replace transaction uses these.</summary>
    public string? PeekFingerprint(string projectId, string path) => FileHashes.TryGetValue(Key(projectId, path), out var file) ? file.Hash : null;

    public void SetFingerprint(string projectId, string path, string fileHash, long updatedAt)
    {
        FileHashes[Key(projectId, path)] = (fileHash, updatedAt);
        UpsertFileHashCalls++;
    }

    /// <summary>Mirrors the real DeleteSourcePathAsync transaction: chunks + fingerprint die together.</summary>
    public void RemoveFingerprint(string projectId, string path) => FileHashes.Remove(Key(projectId, path));

    private static string Key(string projectId, string path) => $"{projectId}\0{path}";
}

/// <summary>IIgnoreRulesProvider fake: per-root rules, defaulting to IgnoreRules.Empty; records
/// every LoadAsync call's root so mid-scan re-read timing can be asserted.</summary>
internal sealed class FakeIgnoreRulesProvider : IIgnoreRulesProvider
{
    private readonly Dictionary<string, IgnoreRules> _afterFirstCallByRoot = [with(IngestPath.PathComparer)];
    private readonly Dictionary<string, IgnoreRules> _rulesByRoot = [with(IngestPath.PathComparer)];

    public List<string> LoadCalls { get; } = [];

    /// <summary>Runs on every load — lets a test delete a file after the digest saw it exist.</summary>
    public Action? OnLoad { get; set; }

    /// <summary>Roots whose cached rules were invalidated, in call order.</summary>
    public List<string> Invalidated { get; } = [];

    public void Invalidate(string root) => Invalidated.Add(root);

    public Task<IgnoreRules> LoadAsync(string root, CancellationToken cancellationToken = default)
    {
        OnLoad?.Invoke();
        LoadCalls.Add(root);
        var current = _rulesByRoot.GetValueOrDefault(root, IgnoreRules.Empty);
        if (_afterFirstCallByRoot.TryGetValue(root, out var after))
        {
            _rulesByRoot[root] = after;
        }

        return Task.FromResult(current);
    }

    public void Set(string root, IgnoreRules rules) => _rulesByRoot[root] = rules;

    public void Set(string root, string content) => Set(root, IgnoreRules.Parse(content));

    /// <summary>
    ///     S5: a deterministic mid-scan edit, independent of any hook timing — the very first
    ///     <see cref="LoadAsync" /> call for <paramref name="root" /> returns <paramref name="before" />;
    ///     every call after that returns <paramref name="after" />, forever. Drives
    ///     <c>WatchCatchUp</c>'s own re-read-at-end-of-pass comparison to disagree exactly once, so a
    ///     genuine second pass is the only way the loop settles.
    /// </summary>
    public void SetTransition(string root, IgnoreRules before, IgnoreRules after)
    {
        _rulesByRoot[root] = before;
        _afterFirstCallByRoot[root] = after;
    }
}

/// <summary>IWatchScanInitiator fake: records every EnqueueInitialScan call, and lets a test assert
/// what was true at the moment the request arrived.</summary>
internal sealed class FakeWatchScanInitiator : IWatchScanInitiator
{
    public List<(string ProjectId, string Path)> Calls { get; } = [];

    /// <summary>Runs when a request arrives — the seam for ordering assertions.</summary>
    public Action<string, string>? OnEnqueue { get; set; }

    public void EnqueueInitialScan(string projectId, string path)
    {
        OnEnqueue?.Invoke(projectId, path);
        Calls.Add((projectId, path));
    }
}

/// <summary>IWatchScanLease fake: grants by default, with injectable results and call counters.</summary>
internal sealed class FakeWatchScanLease : IWatchScanLease
{
    public bool AcquireResult { get; set; } = true;

    public Queue<bool> RenewResults { get; } = new();

    public int ReleaseCalls { get; private set; }

    public Action? OnAcquire { get; set; }

    public Task<bool> TryAcquireAsync(string projectId, string path, CancellationToken cancellationToken = default)
    {
        OnAcquire?.Invoke();
        return Task.FromResult(AcquireResult);
    }

    public Task<bool> TryRenewAsync(string projectId, string path, CancellationToken cancellationToken = default) => Task.FromResult(RenewResults.Count > 0 ? RenewResults.Dequeue() : true);

    public Task ReleaseAsync(string projectId, string path, CancellationToken cancellationToken = default)
    {
        ReleaseCalls++;
        return Task.CompletedTask;
    }
}

/// <summary>IMemoryStore fake: settings + the watch-used slice; the rest is unsupported.</summary>
/// <summary>Counts every file open, so "an unchanged file is never read" is an assertion, not a guess.</summary>
internal sealed class CountingFileContentReader : IFileContentReader
{
    private readonly object _sync = new();

    public List<string> Reads { get; } = [];

    /// <summary>Read just before the file is opened: records how many claims existed at that moment.</summary>
    public Func<int>? ClaimProbe { get; set; }

    public int ClaimCallsAtFirstRead { get; private set; } = -1;

    public Task<string> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (Reads.Count == 0 && ClaimProbe is not null)
            {
                ClaimCallsAtFirstRead = ClaimProbe();
            }

            Reads.Add(path);
        }

        return File.ReadAllTextAsync(path, cancellationToken);
    }

    public int ReadCount
    {
        get
        {
            lock (_sync)
            {
                return Reads.Count;
            }
        }
    }
}

internal sealed class FakeWatchMemoryStore : FakeMemoryStore
{
    private readonly object _sync = new();

    private int _replaceCalls;
    public Dictionary<string, string?> Settings { get; } = [with(StringComparer.Ordinal)];

    // Scheduler jobs run concurrently (Task.Run, concurrency 4) — plain lists would race.
    public List<(string ProjectId, string Path, string Content)> Ingested { get; } = [];

    /// <summary>Which corpus the next successful ingest reports writing to — a test sets this to
    /// simulate a watched file routing to the code corpus instead of memory.</summary>
    public CorpusKind IngestedCorpus { get; set; } = CorpusKind.Memory;

    public List<(string ProjectId, string Path)> DeletedPaths { get; } = [];

    /// <summary>Paths the next replace skips with the given reason — no ingest, no fingerprint, like the real store.</summary>
    public Dictionary<string, SkipReason> SkipReasons { get; } = [with(IngestPath.PathComparer)];

    /// <summary>When set, IngestFileAsync throws it (digest failure injection).</summary>
    public Exception? IngestError { get; set; }

    /// <summary>False makes the next pre-read claim lose, as a second process would see it (ADR-0168 decision 4).</summary>
    public bool DigestClaimGranted { get; set; } = true;

    /// <summary>True makes the replace decline without writing, as a lost in-transaction claim does.</summary>
    public bool DeclineReplace { get; set; }

    public int ClaimCalls { get; private set; }

    public int ReleaseCalls { get; private set; }

    /// <summary>Release count observed when the replace ran — 1 means the pre-read claim was given back first.</summary>
    public int ReleaseCallsAtReplace { get; private set; } = -1;

    public override Task<bool> TryClaimDigestAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        ClaimCalls++;
        return Task.FromResult(DigestClaimGranted);
    }

    /// <summary>False makes the release fail, as a bank that stays busy through the digest's own write would.</summary>
    public bool DigestClaimReleaseFails { get; set; }

    public override Task<bool> ReleaseDigestClaimAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        ReleaseCalls++;
        return Task.FromResult(!DigestClaimReleaseFails);
    }


    /// <summary>Runs while an ingest is about to fail with <see cref="IngestError" />.</summary>
    public Action<string>? OnFailingIngest { get; set; }

    /// <summary>Runs after a successful ingest records content — TCS gating for in-flight digests.</summary>
    public Func<string, Task>? OnIngest { get; set; }

    /// <summary>Mirrors the real transaction: DeleteSourcePathAsync also drops the fingerprint.</summary>
    public Action<string, string>? OnDeletePath { get; set; }

    public TaskCompletionSource FirstIngestTcs { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Fingerprint re-check/write hooks — the fake's stand-in for the real replace transaction.</summary>
    public Func<string, string, string?>? ReadFingerprint { get; set; }

    public Action<string, string, string>? WriteFingerprint { get; set; }

    /// <summary>How many times the digest asked the store to replace a file.</summary>
    public int ReplaceCalls => Volatile.Read(ref _replaceCalls);

    /// <summary>Settings keys whose read throws, like a locked bank.</summary>
    public Dictionary<string, Exception> SettingReadErrors { get; } = [with(StringComparer.Ordinal)];

    /// <summary>Projects the maintenance embed-retry sweep should walk (WP9).</summary>
    public List<string> ProjectIds { get; } = [];

    /// <summary>Pending-embed counts the sweep reads to decide whether to retry a project (WP9).</summary>
    public Dictionary<string, int> PendingCounts { get; } = [];

    public override async Task<int> IngestFileAsync(string projectId, string path, string? context,
        CancellationToken cancellationToken = default)
    {
        if (IngestError is not null)
        {
            OnFailingIngest?.Invoke(path);
            throw IngestError;
        }

        var content = await File.ReadAllTextAsync(path, cancellationToken);
        lock (_sync)
        {
            Ingested.Add((projectId, path, content));
        }

        FirstIngestTcs.TrySetResult();
        if (OnIngest is not null)
        {
            await OnIngest(path);
        }

        return 1;
    }

    /// <summary>Mirrors the real transaction: re-check the fingerprint, then delete, ingest and store it.</summary>
    public override async Task<ReplaceResult> ReplaceIfFileChangedAsync(string projectId, string path, string fileHash,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _replaceCalls);
        ReleaseCallsAtReplace = ReleaseCalls;
        if (DeclineReplace ||
            string.Equals(ReadFingerprint?.Invoke(projectId, path), fileHash, StringComparison.Ordinal))
        {
            return new ReplaceResult(false, CorpusKind.Neither);
        }

        await DeleteSourcePathAsync(projectId, path, cancellationToken);
        if (SkipReasons.TryGetValue(path, out var reason))
        {
            return new ReplaceResult(true, CorpusKind.Neither, reason);
        }

        await IngestFileAsync(projectId, path, null, cancellationToken);
        WriteFingerprint?.Invoke(projectId, path, fileHash);
        return new ReplaceResult(true, IngestedCorpus);
    }

    public override Task<int> DeleteSourcePathAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            DeletedPaths.Add((projectId, path));
        }

        OnDeletePath?.Invoke(projectId, path);
        return Task.FromResult(0);
    }

    public override Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default) =>
        SettingReadErrors.TryGetValue(key, out var error)
            ? Task.FromException<string?>(error)
            : Task.FromResult(Settings.GetValueOrDefault(key));

    public override Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        Settings[key] = value;
        return Task.CompletedTask;
    }

    public override Task<IReadOnlyDictionary<string, string>> GetSettingsByPrefixAsync(string prefix,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(Settings
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Value is not null)
            .ToDictionary(static kv => kv.Key, static kv => kv.Value!));

    public override Task DeleteSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        Settings.Remove(key);
        return Task.CompletedTask;
    }

    public override Task<MemoryStats> GetStatsAsync(string projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new MemoryStats(0, PendingCounts.GetValueOrDefault(projectId), []));

    public override Task<IReadOnlyList<string>> GetProjectIdsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(ProjectIds);
}
