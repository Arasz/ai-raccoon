using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Code;
using AiRaccoon.Core.Memory.Fusion;
using AiRaccoon.Core.Memory.QueryGuard;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.Setup;
using AiRaccoon.Infrastructure.Embedding;
using FluentValidation;
using JetBrains.Annotations;
using ModelContextProtocol;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tools over IMemoryStore — no business logic here (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §6.1).</summary>
public sealed partial class MemoryTools(
    IMemoryStore store,
    IToolGate gate,
    ISearchDispatcher searchDispatcher,
    IQueryGuardService queryGuard,
    IMemoryWriteService writes,
    IMeasurementRecorder measurements,
    ISettingsStore settings,
    ILogger<MemoryTools> logger,
    IEmbeddingService embeddings,
    TimeProvider? timeProvider = null)
{
    private const string ScopeAll = "all";
    private const string ScopeProject = "project";
    private const string ScopeShared = "shared";

    private static readonly SearchQuery.Validator SearchQueryValidator = new();
    private static readonly MemoryWriteRequest.Validator MemoryWriteRequestValidator = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    [McpServerTool(Name = ToolNames.AddMemory, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: keep a fact for later recall, in committed project memory or an isolated workspace. How: workspaceId routes the write " +
        "into that sandbox and outranks context. Effect: one entry committed; a refused write returns stored=false with a reason.")]
    public async Task<ApiEnvelope<WriteResult>> Write(
        [Description("The project id; every memory operation is scoped to a project.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The content to remember.")]
        string content,
        [Description("When set, the write lands in this workspace's isolated context instead of the project, and wins over context.")]
        string? workspaceId = null,
        [Description("Provenance only: which agent wrote this.")]
        string? agentId = null,
        [Description(
            "Optional context label: organises entries without hiding them from a plain search. Ignored when workspaceId is given.")]
        string? context = null,
        [Description("Optional original file path the content came from; chunks of one file share it.")]
        string? sourceFile = null,
        [Description("Optional section slug within the source file (e.g. 'decision'); indexed as a weighted FTS column.")]
        string? section = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.AddMemory, cancellationToken);

        var request = new MemoryWriteRequest(canonical, content, context, agentId, workspaceId, sourceFile, section);
        await MemoryWriteRequestValidator.ValidateAndThrowAsync(request, cancellationToken);

        var entry = await writes.WriteAsync(request, cancellationToken);
        var result = new WriteResult(entry.Hash, entry.Path, entry.Context, entry.CreatedAt, entry.Stored, entry.Reason);
        var envelope = await gate.WrapAsync(canonical, result, cancellationToken);
        return envelope;
    }

    [McpServerTool(Name = ToolNames.Query, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [CommandDescription(
        $"Why: find memory or code when you do not know where it lives. How: scope picks the tiers, entryType the sections, " +
        $"and minRelativeScore=0 disables every floor. Effect: ranked hits and a correlationId for record_usage. Signals " +
        $"describe agreement, never relevance: fusionStrength (0.95 means every leg ranked it first, 0.2 is thin), legs " +
        $"and margin, all computed over the PRE-floor population. A result warning '{SearchWarnings.EngineNotConfiguredPrefix}' " +
        $"means that section is keyword-only — relay '{{command}} model embedding set local' once; " +
        $"'{CodeSearchWarnings.EngineNotConfiguredPrefix}' takes '{{command}} model code set default'.")]
    public async Task<ApiEnvelope<SearchResultList>> Search(
        [Description("The project id.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description(
            "What to search for. Semantic matching reads only the active engine's window (1022 tokens for the bundled model, " +
            "254 on the legacy path), so search an identifying line of a long paste; keyword matching keeps only its " +
            "first 64 distinct words.")]
        string query,
        [Description(
            "The calling agent's session id; blank is refused.")]
        string sessionId,
        [Description("Search scope: all (default), project, or shared.")] [AllowedValues(ScopeAll, ScopeProject, ScopeShared)]
        string scope = ScopeAll,
        [Description("When set, also searches this workspace's isolated context.")]
        string? workspaceId = null,
        [Description(
            "Maximum results (default 8); score floors can serve fewer.")]
        int limit = SearchDefaults.Limit,
        [Description(
            "Relative floor against this response's top hit (default 0.6). Ranking is normalized per response, so the top " +
            "score proves nothing; 0 disables every floor.")]
        double minRelativeScore = SearchDefaults.MinRelativeScore,
        [Description("Per-call override for retrieval.rrfK (bank setting, else 60).")]
        int? rrfK = null,
        [Description("Per-call override for retrieval.ftsWeight (bank setting, else 1).")]
        int? ftsWeight = null,
        [Description("Per-call override for retrieval.vectorWeight (bank setting, else 1).")]
        int? vectorWeight = null,
        [Description("Per-call override for retrieval.sourceLambda (bank setting, else 0.1; range 0..1).")]
        double? sourceLambda = null,
        [Description("Per-call override for retrieval.consolidationThreshold (bank setting, else 0.1; minimum 0).")]
        double? consolidationThreshold = null,
        [Description("Per-call override for retrieval.docScoreFormula: max or sum (bank setting, else max).")]
        [AllowedValues(SearchParameterSettingsKeys.DocScoreMax, SearchParameterSettingsKeys.DocScoreSum, null)]
        string? docScoreFormula = null,
        [Description("Per-call override for retrieval.candidateWindow: max3x100 or max5x50 (bank setting, else max3x100).")]
        [AllowedValues(SearchParameterSettingsKeys.WindowMax3X100, SearchParameterSettingsKeys.WindowMax5X50, null)]
        string? candidateWindow = null,
        [Description("Narrow the project scope to one context; get_statistics lists the labels.")]
        string? contextLabel = null,
        [Description(
            "Comma-separated entry types: memory, code, file. Naming both memory and file applies no type filter, so " +
            "unclassified rows are included.")]
        string entryType = "memory,code,file",
        [Description("Code section only: maximum results, overriding limit.")]
        int? codeLimit = null,
        [Description("Code section only: relative floor, overriding minRelativeScore for the code section.")]
        double? codeMinRelativeScore = null,
        CancellationToken cancellationToken = default)
    {
        var canonicalProjectId = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.Query, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var parsedScope = scope.ToLowerInvariant() switch
        {
            ScopeAll => SearchScope.All,
            ScopeProject => SearchScope.Project,
            ScopeShared => SearchScope.Shared,
            _ => throw new McpException($"invalid-params: Invalid scope '{scope}': expected all, project, or shared.")
        };

        var parsedTypes = ParseEntryTypes(entryType);

        ValidateCodeOverrides(codeLimit, codeMinRelativeScore);


        var searchQuery = BuildValidatedSearchQuery(canonicalProjectId, query, parsedScope, workspaceId, limit,
                minRelativeScore, rrfK, ftsWeight, vectorWeight, contextLabel, sourceLambda,
                consolidationThreshold, docScoreFormula, candidateWindow) with
            {
                EntryTypes = parsedTypes
            };

        var guard = await queryGuard.EvaluateAsync(canonicalProjectId, query, cancellationToken);
        if (guard.Shadowed is var (queryGuardTier, policyName, _))
        {
            Log.QueryGuardShadowVerdict(logger, queryGuardTier.ToString(), canonicalProjectId, policyName ?? "", QueryFingerprint(query));
        }

        if (guard.Verdict.Tier == QueryGuardTier.Refuse)
        {
            throw new RefusedQueryException(
                $"invalid-params: {guard.Verdict.Guidance} Refused query: {QuerySnippet(query)}",
                $"invalid-params: {guard.Verdict.Guidance} Refused query fingerprint ({guard.Verdict.PolicyName}): {QueryFingerprint(query)}");
        }

        var correlationId = Guid.CreateVersion7().ToString("N");
        var dispatch = await searchDispatcher.DispatchAsync(searchQuery, scope, correlationId,
            sessionId, codeLimit, codeMinRelativeScore,
            cancellationToken);

        if (dispatch.MemorySearchResults is not null)
        {
            var queryHash = !parsedTypes.HasFlag(EntryType.Code) ? ContentHash.OfValue(query) : null;
            RecordSearchMeasurements(dispatch.MemorySearchResults, queryHash, correlationId, canonicalProjectId);
        }

        var warning = await ComposeWarningAsync(guard.Verdict, query, parsedTypes, dispatch.CodeWarning, cancellationToken);
        var envelope = await gate.WrapAsync(canonicalProjectId, BuildSearchResultList(dispatch, warning, searchQuery), cancellationToken);
        return envelope with { Meta = envelope.Meta with { CorrelationId = correlationId } };
    }

    /// <summary>Mirrors the scope validation pattern: normalized case-insensitively, rejected fail-fast on a typo.</summary>
    private static EntryType ParseEntryTypes(string value)
    {
        try
        {
            return EntryTypeParameter.Parse(value);
        }
        catch (ArgumentException ex)
        {
            throw new McpException($"invalid-params: {ex.Message}");
        }
    }

    /// <summary>
    ///     S5: codeLimit/codeMinRelativeScore override limit/minRelativeScore for the code
    ///     section only — SearchQueryValidator enforces the same two rules for their un-prefixed
    ///     counterparts, so a section override must fail exactly the same way, not pass through
    ///     silently into an empty section.
    /// </summary>
    private static void ValidateCodeOverrides(int? codeLimit, double? codeMinRelativeScore)
    {
        if (codeLimit is <= 0)
        {
            throw new McpException($"invalid-params: codeLimit must be greater than 0 (was {codeLimit}).");
        }

        if (codeMinRelativeScore is < 0.0 or > 1.0)
        {
            throw new McpException(
                $"invalid-params: codeMinRelativeScore must be between 0 and 1 inclusive (was {codeMinRelativeScore}).");
        }
    }

    /// <summary>
    ///     query's one warning string. QueryLengthGuard is always on -- a fact about the
    ///     embedding window, not a togglable policy -- so it is evaluated here unconditionally, never
    ///     through IQueryGuardService (a disabled guard must not silence it), against the active
    ///     memory engine's budget whichever kind was requested.
    /// </summary>
    private async Task<string?> ComposeWarningAsync(QueryGuardVerdict guardVerdict, string query,
        EntryType entryTypes, string? codeWarning, CancellationToken cancellationToken)
    {
        var lengthBudget = await MemoryQueryBudgetTokensAsync(cancellationToken);
        return SearchWarnings.Compose(guardVerdict, QueryLengthGuard.Evaluate(query, lengthBudget),
            await MemoryEngineWarningAsync(entryTypes, cancellationToken), codeWarning);
    }

    /// <summary>
    ///     The memory leg's engine note: `embedding.provider` unset means FTS5-only memory search
    ///     (F6), the same state doctor reports. Null for kind=code, whose leg never runs — reading
    ///     the setting then would be work with no consumer.
    /// </summary>
    private async Task<string?> MemoryEngineWarningAsync(EntryType entryTypes, CancellationToken cancellationToken)
    {
        if (entryTypes == EntryType.Code)
        {
            return null;
        }

        var provider = await settings.GetSettingAsync(EmbeddingSettingsKeys.Provider, cancellationToken);
        return SearchWarnings.MemoryEngineWarning(provider);
    }

    /// <summary>
    ///     QueryLengthGuard's reported budget must track the ACTIVE memory engine, not the bundled
    ///     model's fixed default -- resolved via IEmbeddingService.ResolveChunkBudgetFor (D6/D9), the same
    ///     number EntryEmbedder.EmbedQueryAsync will actually trim to. An unconfigured provider
    ///     resolves as "local" (the bundled model the remedy activates), so the guard's number still
    ///     matches what a fresh bank would do once fixed.
    /// </summary>
    private async Task<int> MemoryQueryBudgetTokensAsync(CancellationToken cancellationToken)
    {
        var provider = await settings.GetSettingAsync(EmbeddingSettingsKeys.Provider, cancellationToken);
        var model = await settings.GetSettingAsync(EmbeddingSettingsKeys.Model, cancellationToken);
        var resolvedProvider = string.IsNullOrWhiteSpace(provider) ? "local" : provider;
        return embeddings.ResolveChunkBudgetFor(new EmbeddingSettings(resolvedProvider, model, null, null));
    }

    /// <summary>
    ///     S3 join: the P4 sidecar onto the MCP envelope by hash. Dict-by-hash (not a parallel
    ///     list): the affinity reorder (SearchResultMerger.Merge) and the floor/limit permute
    ///     Results order, so a positional coupling would misalign; a hash key survives reorder,
    ///     gives consumers O(1) lookup, and lets an absent hash mean "no evidence" with no
    ///     placeholder. Iterates memory Results only: code hashes live in a separate namespace
    ///     (§8) and floored-out sidecar entries stay out (S10 bounded payload: returned rows
    ///     only). An empty served set carries no evidence and no stats (G3). Ranking is never
    ///     touched in name, position, or semantics. The absolute-relevance judgement runs first
    ///     (SearchRelevance.Judge): it drops rows below the absolute floor and decides the unranked
    ///     marker, and the join below covers the surviving rows only.
    /// </summary>
    private static SearchResultList BuildSearchResultList(SearchDispatchResult dispatch, string? warning, SearchQuery query)
    {
        if (dispatch.Results.Count == 0)
        {
            return new SearchResultList(dispatch.Results, warning, dispatch.CodeResults);
        }

        var sidecar = dispatch.MemorySearchResults;
        var judgement = SearchRelevance.Judge(dispatch.Results, sidecar?.EvidenceByHash, sidecar?.Stats, query.MinRelativeScore,
            sidecar?.AllTermsMatched, sidecar?.RelevanceFloor);
        var truncation = TruncationFor(judgement.Results.Count, dispatch.Results.Count, query, sidecar?.DroppedByFloor ?? 0,
            sidecar?.RelevanceFloor ?? SearchRelevance.AbsoluteRelevanceFloor);
        if (judgement.Results.Count == 0)
        {
            return new SearchResultList(judgement.Results, warning, dispatch.CodeResults, Truncation: truncation);
        }

        if (sidecar?.EvidenceByHash is not { } evidence)
        {
            return new SearchResultList(judgement.Results, warning, dispatch.CodeResults, null, sidecar?.Stats, judgement.Unranked, truncation);
        }

        var joined = new Dictionary<string, RetrievalEvidence>(judgement.Results.Count, StringComparer.Ordinal);
        foreach (var result in judgement.Results)
        {
            if (evidence.TryGetValue(result.Hash, out var item))
            {
                joined[result.Hash] = item;
            }
        }

        return new SearchResultList(judgement.Results, warning, dispatch.CodeResults,
            joined.Count > 0 ? joined : null, sidecar.Stats, judgement.Unranked, truncation);
    }

    /// <summary>
    ///     A response short of its requested limit reports the floor cuts that shortened it: one
    ///     entry per floor that dropped candidates (name, threshold, count). A response that fills
    ///     the limit stays clean, and so does one that is short because the bank simply ends.
    /// </summary>
    private static IReadOnlyList<FloorTruncation>? TruncationFor(
        int served, int preAbsoluteCount, SearchQuery query, int droppedByRelativeFloor, double absoluteFloor)
    {
        if (served >= query.Limit)
        {
            return null;
        }

        List<FloorTruncation>? truncation = null;
        if (droppedByRelativeFloor > 0)
        {
            (truncation ??= []).Add(new FloorTruncation(SearchRelevance.RelativeFloorName, query.MinRelativeScore, droppedByRelativeFloor));
        }

        var droppedByAbsoluteFloor = preAbsoluteCount - served;
        if (droppedByAbsoluteFloor > 0)
        {
            (truncation ??= []).Add(new FloorTruncation(SearchRelevance.AbsoluteRelevanceFloorName, absoluteFloor, droppedByAbsoluteFloor));
        }

        return truncation;
    }

    /// <summary>
    ///     Builds the query from the wire values: enum strings are parsed and rejected on typo,
    ///     the identity rules run, and the provided tuning values are range-checked fail-fast via
    ///     the resolved record's rule set (unset options fall back to valid constants).
    /// </summary>
    private static SearchQuery BuildValidatedSearchQuery(
        string projectId, string query, SearchScope scope, string? workspaceId, int limit,
        double minRelativeScore, int? rrfK, int? ftsWeight, int? vectorWeight, string? contextLabel,
        double? sourceLambda, double? consolidationThreshold, string? docScoreFormula, string? candidateWindow)
    {
        DocScoreFormula? parsedFormula = null;
        if (docScoreFormula is not null)
        {
            parsedFormula = SearchParameterSettingsKeys.ParseDocScoreFormula(docScoreFormula)
                            ?? throw new McpException($"invalid-params: Invalid docScoreFormula '{docScoreFormula}': expected 'max' or 'sum'.");
        }

        CandidateWindowMode? parsedWindow = null;
        if (candidateWindow is not null)
        {
            parsedWindow = SearchParameterSettingsKeys.ParseCandidateWindow(candidateWindow)
                           ?? throw new McpException($"invalid-params: Invalid candidateWindow '{candidateWindow}': expected 'max3x100' or 'max5x50'.");
        }

        var searchQuery = new SearchQuery(projectId, query, scope, workspaceId, limit, minRelativeScore,
            rrfK, ftsWeight, vectorWeight, contextLabel, sourceLambda, consolidationThreshold, parsedFormula, parsedWindow);

        SearchQueryValidator.ValidateAndThrow(searchQuery);
        SearchParameters.FromSources(searchQuery);
        return searchQuery;
    }

    [McpServerTool(Name = ToolNames.GetIndex, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description("Why: see which files the bank holds before searching or ingesting. How: read the result as a path tree, where a file is an empty object. Effect: every indexed path.")]
    public async Task<ApiEnvelope<ListResult>> List(
        [Description("The project id.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetIndex, cancellationToken);
        var files = await store.ListFilesAsync(canonical, cancellationToken);
        var result = new ListResult(FileTreeNode.From(JsonNode.Parse(files)));
        var envelope = await gate.WrapAsync(canonical, result, cancellationToken);
        return envelope;
    }

    [McpServerTool(Name = ToolNames.DeleteMemory, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: remove a memory entry. How: pass exactly one of hash or context; any chunk hash deletes the whole multi-chunk write. " +
        "Effect: rows deleted; an unknown hash or context reports 0, not an error.")]
    public async Task<ApiEnvelope<DeletedResult>> DeleteMemory(
        [Description(ToolText.ProjectId)] string? projectId = null,
        [Description("A content hash; any chunk of a multi-chunk write reaches the whole write. Omit when context is given.")]
        string? hash = null,
        [Description("A context label; deletes every entry under it. Omit when hash is given.")]
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Destructive, ToolNames.DeleteMemory, cancellationToken);
        if (string.IsNullOrWhiteSpace(hash) == string.IsNullOrWhiteSpace(context))
        {
            throw new ArgumentException("delete_memory takes exactly one of hash or context.");
        }

        var deleted = !string.IsNullOrWhiteSpace(hash)
            ? await store.DeleteAsync(canonical, hash, cancellationToken)
            : await store.DeleteContextAsync(canonical, context!, cancellationToken);
        return await gate.WrapAsync(canonical, new DeletedResult(deleted), cancellationToken);
    }

    [McpServerTool(Name = ToolNames.Ingest, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [CommandDescription(
        "Why: index a file or a directory tree now. How: the path must be inside the ingest scope ({command} settings security scope " +
        "add); use add_watch instead when it must stay current. Effect: new and changed files indexed, unchanged ones " +
        "counted as 0.")]
    public async Task<ApiEnvelope<IngestOutcome>> Ingest(
        [Description(ToolText.ProjectId)] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("Absolute path of a file or a directory inside the project's ingest scope.")]
        string path,
        [Description("Context label for every indexed file; the project's default context when omitted.")]
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.Ingest, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var outcome = Directory.Exists(path)
            ? new IngestOutcome(IngestTarget.Directory, await store.IngestDirectoryAsync(canonical, path, context, cancellationToken))
            : new IngestOutcome(IngestTarget.File, await store.IngestFileAsync(canonical, path, context, cancellationToken));
        return await gate.WrapAsync(canonical, outcome, cancellationToken);
    }

    /// <summary>
    ///     Tags each of the nine search phases plus the measured total — plus the fusion diff,
    ///     present only when the no-fusion-regression flag is on (docs/adr/0078) — with the query
    ///     hash and correlation id and hands them to the recorder; never the query text itself
    ///     (SqliteMetricsStore's save-time allowlist rejects it). queryHash is null for a
    ///     code-adjacent kind (kind=both): the metrics table never leaves the machine (stripped
    ///     from every pushed snapshot per ADR-0098, like search_quality), so a code-adjacent
    ///     query's content hash is excluded the same way as defense-in-depth. Best-effort: a
    ///     throwing recorder must never fail or slow the search (WP3).
    /// </summary>
    private void RecordSearchMeasurements(SearchResults results, string? queryHash, string correlationId, string projectId)
    {
        try
        {
            var recordedAt = _timeProvider.GetUtcNow();
            foreach (var (name, value) in results.Timings.Measurements())
            {
                measurements.Record(new Measurement(name, MeasurementKind.Histogram, value.TotalMilliseconds,
                    "ms", recordedAt, projectId, queryHash, correlationId));
            }

            foreach (var (name, value, unit) in results.Fusion?.Measurements() ?? [])
            {
                measurements.Record(new Measurement(name, MeasurementKind.Gauge, value,
                    unit, recordedAt, projectId, queryHash, correlationId));
            }

            foreach (var (name, value, unit) in FusionSignalMeasurements(results))
            {
                measurements.Record(new Measurement(name, MeasurementKind.Gauge, value,
                    unit, recordedAt, projectId, queryHash, correlationId));
            }
        }
        catch (Exception ex)
        {
            Log.PhaseMeasurementRecordingFailed(logger, ex, correlationId);
        }
    }

    /// <summary>
    ///     Stage-1 response-shape series (plan §5, P6b): top_strength is the max fusion strength
    ///     over the served rows that carry evidence — reorder-invariant, equal to rank-1 strength
    ///     when nothing reordered — while top_margin and legs_fired come from Stats. Skip-null:
    ///     a missing margin or leg set emits no series at all (M8 — a 0.0 sentinel would poison
    ///     Stage-2 distributions). Carries the caller's queryHash unchanged, so the
    ///     code-adjacent null rule applies to these series exactly as to the phase series.
    /// </summary>
    private static IEnumerable<GaugeReading> FusionSignalMeasurements(SearchResults results)
    {
        double? topStrength = null;
        if (results.EvidenceByHash is { } byHash)
        {
            foreach (var row in results.Results)
            {
                if (byHash.TryGetValue(row.Hash, out var evidence))
                {
                    topStrength = topStrength is null
                        ? evidence.FusionStrength
                        : Math.Max(topStrength.Value, evidence.FusionStrength);
                }
            }
        }

        if (topStrength is { } strength)
        {
            yield return new GaugeReading(FusionStats.TopStrengthMetric, strength, "ratio");
        }

        if (results.Stats is not { } stats)
        {
            yield break;
        }

        if (stats.TopMargin is { } margin)
        {
            yield return new GaugeReading(FusionStats.TopMarginMetric, margin, "ratio");
        }

        yield return new GaugeReading(FusionStats.LegsFiredMetric, stats.ParticipatingLegs.Count, "legs");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRunRegex();

    /// <summary>Single-line, whitespace-collapsed echo of the query for the caller's own refusal result, capped at 200 chars.</summary>
    private static string QuerySnippet(string query)
    {
        var collapsed = WhitespaceRunRegex().Replace(query, " ").Trim();
        return collapsed.Length <= 200 ? collapsed : $"{collapsed[..200]}…";
    }

    /// <summary>The refused query's raw length and content hash — the whole identity server-side channels keep, never its text.</summary>
    private static string QueryFingerprint(string query) => $"{query.Length} chars, sha256 {ContentHash.OfValue(query)}";

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record WriteResult(
        [property: Description("Content hash of the stored entry.")]
        string Hash,
        [property: Description("Path of the stored entry.")]
        string Path,
        [property: Description("Context that contains the entry.")]
        string Context,
        [property: Description("Unix timestamp when the entry was created.")]
        long CreatedAt,
        [property: Description("True when the entry was stored.")]
        bool Stored = true,
        [property: Description("Reason the entry was not stored, when Stored is false.")]
        string? Reason = null);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record GetResult(
        [property: Description("Content hash of the entry.")]
        string Hash,
        [property: Description("Stored entry content.")]
        string Value,
        [property: Description("Path of the entry.")]
        string Path,
        [property: Description("Context that contains the entry.")]
        string Context,
        [property: Description("Unix timestamp when the entry was created.")]
        long CreatedAt);

    /// <summary>
    ///     Warning is set only by the query guard's annotate tier (docs/adr/0040) or a corpus's
    ///     degraded-mode note (the memory engine's, or the code section's): a non-null value never
    ///     changes Results. Code is null (and omitted from the wire,
    ///     <see cref="JsonIgnoreCondition.WhenWritingNull" />) for kind=memory — the pinned envelope
    ///     contract (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §3.6): kind=memory
    ///     serializes the exact legacy shape, no "code" key at all.
    ///     Unranked is the explicit marker for rankings with no absolute relevance backing, and
    ///     Truncation reports the floor cuts behind a response short of its limit; both are omitted
    ///     from the wire unless set (<see cref="JsonIgnoreCondition.WhenWritingDefault" />).
    /// </summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record SearchResultList(
        [property: Description("Memory results ordered by rank.")]
        IReadOnlyList<MemorySearchResult> Results,
        [property: Description("Warning about degraded search, when present.")]
        string? Warning = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [property: Description("Code search results, when the query included code.")]
        IReadOnlyList<CodeSearchResult>? Code = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [property: Description("Per-hash retrieval evidence, when available.")]
        IReadOnlyDictionary<string, RetrievalEvidence>? EvidenceByHash = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [property: Description("Fusion statistics for this response, when enough results exist.")]
        FusionStats? FusionStats = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        [property: Description("True when the ranking has no absolute relevance backing.")]
        bool Unranked = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [property: Description("Score-floor cuts for a response that has fewer results than its limit.")]
        IReadOnlyList<FloorTruncation>? Truncation = null);

    /// <summary>One score floor's truncation report: which floor, its threshold, and how many candidates it dropped.</summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record FloorTruncation(
        [property: Description("Name of the score floor that removed candidates.")]
        string Floor,
        [property: Description("Threshold used by the score floor.")]
        double Threshold,
        [property: Description("Number of candidates removed by the score floor.")]
        int Dropped);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record ListResult(
        [property: Description("The indexed files as a tree: each key is a path segment; a file is an empty object, a directory holds its children.")]
        FileTreeNode Files);

    /// <summary>One level of the file tree: path segment to its children; a file has none.</summary>
    public sealed class FileTreeNode() : Dictionary<string, FileTreeNode>(StringComparer.Ordinal)
    {
        /// <summary>The tree the store serialized, rebuilt node by node in its order.</summary>
        internal static FileTreeNode From(JsonNode? json)
        {
            var node = new FileTreeNode();
            if (json is not JsonObject children)
            {
                return node;
            }

            foreach (var (segment, child) in children)
            {
                node[segment] = From(child);
            }

            return node;
        }
    }


    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record DeletedResult(
        [property: Description("Number of entries deleted by the operation.")]
        int Deleted);


    private static partial class Log
    {
        /// <summary>Kept here, not in Core: the guard decides, the host reports (docs/adr/0065).</summary>
        [LoggerMessage(EventId = 920, Level = LogLevel.Information,
            Message = "Query guard (shadow) would have returned {Tier} for project {ProjectId} via {PolicyName}; query fingerprint: {QueryFingerprint}")]
        public static partial void QueryGuardShadowVerdict(ILogger logger, string tier, string projectId, string policyName, string queryFingerprint);

        [LoggerMessage(EventId = 921, Level = LogLevel.Warning,
            Message = "Failed to record search phase measurements for correlation {CorrelationId}")]
        public static partial void PhaseMeasurementRecordingFailed(ILogger logger, Exception exception, string correlationId);
    }
}
