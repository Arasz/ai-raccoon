using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Code;
using AiRaccoon.Core.SearchQuality;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AiRaccoon.Tools;

/// <summary>Reads one hash from the explicitly selected entry type.</summary>
public sealed partial class EntryTools(
    IMemoryStore store,
    ICodeSearchService codeSearch,
    IToolGate gate,
    IEntryKindClassifier classifier,
    ISearchQualityService quality,
    ILogger<EntryTools> logger)
{
    [McpServerTool(Name = ToolNames.GetEntry, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description("Reads one entry by hash from the required single entryType: memory, file, or code. A hash absent from the selected type is unknown-hash; other types are never used as fallback.")]
    public async Task<ApiEnvelope<GetEntryResult>> GetEntry(
        [Description("The project id; every memory operation is scoped to a project.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The content hash to read.")]
        string hash,
        [Description("Required single entry type: memory, file, or code. Composite types are refused.")] [AllowedValues(EntryTypeParameter.Memory, EntryTypeParameter.File, EntryTypeParameter.Code)]
        string entryType,
        [Description(
            "Optional: the correlationId of the query that served this hash. When given, the read also records the entry as used for that query, as record_usage would; a failed record never fails the read.")]
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetEntry, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);

        EntryType requested;
        try
        {
            requested = EntryTypeParameter.Single(EntryTypeParameter.Parse(entryType));
        }
        catch (ArgumentException ex)
        {
            throw new McpException($"invalid-params: {ex.Message}");
        }

        GetEntryResult result;
        if (requested == EntryType.Code)
        {
            var code = await codeSearch.GetAsync(canonical, hash, cancellationToken)
                       ?? throw new UnknownHashException(hash, canonical);
            result = new GetEntryResult(code.Hash, code.Value, code.Path, null, 0, code.LineStart,
                code.LineEnd, SearchKindWireNames.Code, EntryTypeParameter.Code);
        }
        else
        {
            var kind = requested == EntryType.Memory ? EntryKind.Memory : EntryKind.File;
            var entry = await store.GetAsync(canonical, hash, cancellationToken, kind)
                        ?? throw new UnknownHashException(hash, canonical);
            result = new GetEntryResult(entry.Hash, entry.Value, entry.Path, entry.Context, entry.CreatedAt,
                null, null, SearchKindWireNames.Memory, classifier.ToStoredValue(kind));
        }

        await RecordUseAsync(canonical, correlationId, hash, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    /// <summary>Best-effort usage record: it writes only the search-quality row, and a failure is logged, never thrown.</summary>
    private async Task RecordUseAsync(string projectId, string? correlationId, string hash, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            return;
        }

        try
        {
            await quality.RecordFollowThroughAsync(projectId, correlationId, hash, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.UsageRecordFailed(logger, ex, correlationId);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1017, Level = LogLevel.Warning,
            Message = "get_entry could not record the entry as used for correlation {CorrelationId}; the read still succeeded")]
        public static partial void UsageRecordFailed(ILogger logger, Exception exception, string correlationId);
    }

    /// <summary>
    ///     One shape for both corpora. The code-only fields are null for a memory entry and the
    ///     context and creation time are null for a code chunk — a code chunk has no memory
    ///     context and no creation timestamp of its own.
    ///     <para>
    ///         <c>Corpus</c> names the corpus that owns the hash: memory or code.
    ///     </para>
    ///     <c>EntryKind</c> names the selected taxonomy: memory, file, or code.
    /// </summary>
    public sealed record GetEntryResult(
        [property: Description("Content hash of the entry.")]
        string Hash,
        [property: Description("Stored entry content.")]
        string Value,
        [property: Description("Path of the entry.")]
        string Path,
        [property: Description("Memory context of the entry; null for code chunks.")]
        string? Context,
        [property: Description("Unix timestamp when the memory entry was created; null for code chunks.")]
        long? CreatedAt,
        [property: Description("First source line of a code chunk; null for memory entries.")]
        int? LineStart,
        [property: Description("Last source line of a code chunk; null for memory entries.")]
        int? LineEnd,
        [property: Description("The corpus that owns the hash: memory or code.")]
        string Corpus,
        [property: Description("Selected entry type: memory, file, or code.")]
        string EntryKind);
}
