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

/// <summary>Thin MCP tools over IMemoryStore — no business logic here (see docs/work/features-agent-memory/spec-issue-1.md §6.1).</summary>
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
        "Writes content into memory. Writes land in the project's committed context by default; naming a workspace_id routes them into that isolated workspace, and workspace_id wins over context when both are supplied (the sandbox has priority). A write may be refused (e.g. it matched a noise policy) — check stored: a refused write has stored=false and a reason naming what rejected it, and hash is empty.")]
    public async Task<ApiEnvelope<WriteResult>> Write(
        [Description("The project id; every memory operation is scoped to a project.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The content to remember.")]
        string content,
        [Description("When set, the write lands in this workspace's isolated context instead of the project context. Wins over context when both are supplied (the sandbox has priority).")]
        string? workspaceId = null,
        [Description("Provenance only: which agent wrote this.")]
        string? agentId = null,
        [Description(
            "Optional context label for this entry, instead of the default project/workspace context. A context organises entries inside the project; it does not hide them — a plain project search still finds them. Ignored when workspace_id is supplied: the workspace wins (the sandbox has priority).")]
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
        $"Hybrid semantic search over the bank. projectId=shared directly reads shared documents and promoted knowledge (scope all/shared only, without labels/workspaces). scope=all (default) searches shared + project (+ workspace when named); scope=project searches the project only; scope=shared searches shared documents and promoted knowledge. A project scope covers every context in the project unless contextLabel narrows it to one. sessionId is required: every agent has a session, and the id is stored verbatim on the search_quality row. Entry type defaults to memory,code,file, with each section ranked by its own hybrid. Every search records a search_quality row and returns meta.correlationId for grade and follow-through. Selections including Memory or File store the memory leg count and files. Code-only stores the code count with an empty file list. Code paths never enter the table. A result warning of '{SearchWarnings.EngineNotConfiguredPrefix}' means the memory section is keyword-only because the memory embedding engine is not installed: relay '{{command}} model embedding set local' to the user once and treat the memory hits as incomplete; re-running the search changes nothing until that command runs. A result warning of '{CodeSearchWarnings.EngineNotConfiguredPrefix}' means the code section is keyword-only because the code embedding engine is not installed: relay '{{command}} model code set default' to the user once and treat the code hits as incomplete; re-running the search changes nothing until that command runs. The response may carry an evidenceByHash map (hash → retrieval evidence): fusionStrength (0-1, the fraction of the strongest leg agreement this query could have produced — ~0.95 means every firing leg ranked it first, ~0.2 is thin), legs (which legs agreed and at which ranks; a single-leg entry is itself a thin-response tell), and cosine (the vector leg's raw content-embedding similarity to the query, when a vector leg participated and reported one — a hash-comparable magnitude, never the structure-blended score legs/order use). The response may carry fusionStats (topMargin/topVsMedian over pre-normalization raws, plus maxPossible and participatingLegs). A flat margin plus a single-leg top is the measurable 'best of a bad lot' signature — a thin response, not a verdict. These signals claim no relevance (no relevance value is computed); margins are computed over the PRE-floor candidate population, not the served set. A response with unranked: true ranks rows that carry no absolute relevance backing (flat margin, one leg, no row clearing the absolute relevance floor or containing every query term) — candidates to verify, not answers. An absolute relevance floor drops rows whose fused content cosine is below the engine's calibrated floor (0.79 for the bundled model, 0.35 for an engine that declares none) unless the row's text contains every query term (a keyword match on an identifier such as a ticket key is kept whatever its cosine), so a zero-overlap query comes back empty. A response short of its requested limit reports the cuts as truncation:[{{floor, threshold, dropped}}].")]
    public async Task<ApiEnvelope<SearchResultList>> Search(
        [Description("The project id.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description(
            "The search query. Semantic matching only sees roughly the first N tokens — the active " +
            "memory embedding engine's own window (1022 tokens for the bundled model from 1.54.0; " +
            "a result warning names the real number when a query is long enough to hit it) — for a " +
            "long paste (a log, stack trace, test output), search its " +
            "identifying line (exception type, error code, failing test name) instead of the whole " +
            "dump. Keyword matching covers a query of 64 words or fewer in full; a longer query is " +
            "capped to its first 64 distinct words, stopwords dropped. When entryType includes code, the " +
            "code leg has its own, separately-sized engine window and its own trim warning — a query " +
            "trimmed for one leg may still fit the other in full.")]
        string query,
        [Description(
            "The calling agent's session id. Required attribution, stored verbatim on the search_quality row; " +
            "blank is rejected fail-fast.")]
        string sessionId,
        [Description("Search scope: all (default), project, or shared.")] [AllowedValues(ScopeAll, ScopeProject, ScopeShared)]
        string scope = ScopeAll,
        [Description("When set, also searches this workspace's isolated context.")]
        string? workspaceId = null,
        [Description(
            "Maximum results (default 8). The score floors can serve fewer than this even when the bank holds more matches; when that shortens the response, truncation names the floor that dropped rows and how many.")]
        int limit = SearchDefaults.Limit,
        [Description(
            "Relative floor: keeps results scoring at least this fraction of THIS response's top hit (default 0.6). " +
            "Ranking is normalized per response, so rank 1 always scores 1.0 even when nothing in the bank answers the " +
            "query — a high score is not evidence of a good match, and this is not an absolute quality bar. Use it to " +
            "keep only hits in the same league as the best one; see ADR-0047 and ADR-0096. Pass 0 for full recall: " +
            "it disables every score floor, the absolute relevance floor included.")]
        double minRelativeScore = SearchDefaults.MinRelativeScore,
        [Description(
            "RRF cutoff for the hybrid fusion (bank setting retrieval.rrfK, else 60); a result scores weight / (k + rank) per modality list.")]
        int? rrfK = null,
        [Description("Weight of the keyword (FTS5) list in the RRF fusion (bank setting retrieval.ftsWeight, else 1).")]
        int? ftsWeight = null,
        [Description("Weight of the semantic (vector) list in the RRF fusion (bank setting retrieval.vectorWeight, else 1).")]
        int? vectorWeight = null,
        [Description(
            "Adjacent-chunk sibling boost: a same-source chunk at index N±1 adds this much to the chunk's score (bank setting retrieval.sourceLambda, else 0.1; valid range 0..1).")]
        double? sourceLambda = null,
        [Description(
            "Consolidation threshold: sibling visibility floor and the merge gap for weak adjacent siblings (bank setting retrieval.consolidationThreshold, else 0.1; must be >= 0).")]
        double? consolidationThreshold = null,
        [Description("Document-score formula used as the secondary sort key: \"max\" or \"sum\" (bank setting retrieval.docScoreFormula, else \"max\").")]
        [AllowedValues(SearchParameterSettingsKeys.DocScoreMax, SearchParameterSettingsKeys.DocScoreSum, null)]
        string? docScoreFormula = null,
        [Description(
            "Per-modality candidate depth policy before RRF fusion: \"max3x100\" or \"max5x50\" (bank setting retrieval.candidateWindow, else \"max3x100\").")]
        [AllowedValues(SearchParameterSettingsKeys.WindowMax3X100, SearchParameterSettingsKeys.WindowMax5X50, null)]
        string? candidateWindow = null,
        [Description("Narrows the project scope to one context. Omit it to search every context in " +
                     "the project (the default); get_statistics lists the labels in use.")]
        string? contextLabel = null,
        [Description(
            "Comma-separated entry types: memory, code, file. Any set naming both memory and file (the default memory,code,file included) applies no type filter to memory hits, so unclassified rows are included. Narrower sets select declared types only. Code is project-scoped; shared-only queries return no code hits.")]
        string entryType = "memory,code,file",
        [Description("Code section only: maximum results, overriding limit for the code section (bank setting unaffected).")]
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
    [Description("Lists the bank's indexed files as a tree of path segments: a file is an empty object, a directory holds its children. Returns {files}. get_entry reads one entry; query searches.")]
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
        "Deletes committed memory, by exactly one of hash or context. A hash deletes the whole write behind it: the chunks of a multi-chunk add_memory share one write, so any chunk hash deletes all of them. " +
        "A context deletes every entry stored under that label. Returns {deleted}, the true row count; an unknown hash or context is not an error and reports 0. " +
        "Passing both or neither is refused with invalid-argument. There is no update: to change a memory, delete it and add_memory the new text.")]
    public async Task<ApiEnvelope<DeletedResult>> DeleteMemory(
        [Description(ToolText.ProjectId)] string? projectId = null,
        [Description("A content hash from query or get_entry. Any chunk of a multi-chunk write reaches the whole write. Omit when context is given.")]
        string? hash = null,
        [Description("A context label (get_statistics section=store lists them). Deletes every entry under it. Omit when hash is given.")]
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
        "Indexes a file, or a directory tree recursively, from disk into memory; unchanged files are skipped. Returns {target, count}: for a file, count is 1 when indexed and 0 when unchanged or skipped; for a directory, the files indexed (unchanged files count 0). " +
        "The path must lie inside the project's ingest scope ({command} settings ingest scope add); an unscoped project refuses every ingest with path-outside-scope. " +
        "For a directory that should stay current, use add_watch instead.")]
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
    ///     contract (docs/work/2026-08-21-code-search-implementation-plan.md §3.6): kind=memory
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
