using System.ComponentModel;
using System.Text.Json.Serialization;

/// <param name="ContentCosine">
///     The vector leg's raw content-embedding cosine similarity to the query — set only by the
///     dual-vector builder, distinct from <paramref name="Ranking" /> (the alpha-fused score that
///     orders that leg). Transport-only for the evidence join: never serialized to the response.
/// </param>
/// <param name="EntryKind">
///     The kind the row holds — <c>memory</c>, <c>file</c>, or <c>none</c> for an unclassified
///     row; pass it as <c>get_entry</c>'s <c>entryType</c> to read the hit back.
/// </param>
public sealed record MemorySearchResult(
    [property: Description("Content hash of the matching memory entry.")]
    string Hash,
    [property: Description("Normalized rank score for this result within the response.")]
    double Ranking,
    [property: Description("Memory or source-file path for the result.")]
    string Path,
    [property: Description("Text excerpt returned for the matching entry.")]
    string Snippet,
    [property: Description("Source file for a chunked result, when known.")]
    string? SourceFile = null,
    [property: Description("Zero-based chunk index for a chunked result.")]
    int ChunkIndex = 0,
    [property: Description("Total chunk count for the source file.")]
    int TotalChunks = 0,
    [property: JsonIgnore] double? ContentCosine = null,
    [property: Description("Stored entry type: memory, file, or none when unclassified.")]
    string? EntryKind = null);
