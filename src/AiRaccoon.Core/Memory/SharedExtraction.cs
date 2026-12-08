using System.ComponentModel;

namespace AiRaccoon.Core.Memory;

/// <summary>Whether the extraction proposes candidates or promotes them into the shared tier.</summary>
public enum ExtractMode
{
    Propose = 0,
    Promote = 1
}

/// <summary>One project-scoped row considered for sharing (pool filtered by the store: project scope, embedded).</summary>
public sealed record ExtractionCandidateRow(
    string Hash,
    string Path,
    string Value,
    string? SourceFile,
    double Rating,
    int AccessCount,
    DateTimeOffset CreatedAt,
    int? TtlDays,
    string? SourceType = null);

/// <summary>
///     A ranked candidate with the mechanical reasons it scored. Only Score and Reasons fed
///     the ranking — Rating/AccessCount are informational context v3 does not read (ADR-0018).
/// </summary>
public sealed record ShareCandidate(
    [property: Description("Content hash of the candidate.")]
    string Hash,
    [property: Description("Path of the candidate in its source project.")]
    string Path,
    [property: Description("Short preview of the candidate content.")]
    string ValuePreview,
    [property: Description("Score used to rank the candidate for sharing.")]
    double Score,
    [property: Description("Informational only — not a scoring input.")]
    double Rating,
    [property: Description("How many search result sets this hash appeared in — not a usage count, and not a scoring input.")]
    int AccessCount,
    [property: Description("Time when the source entry was created.")]
    DateTimeOffset CreatedAt,
    [property: Description("Reasons that contributed to this candidate's rank.")]
    IReadOnlyList<string> Reasons,
    [property: Description("Source file for a chunked candidate, when known.")]
    string? SourceFile);

/// <summary>
///     Extraction outcome: ranked candidates; in promote mode the hashes actually created
///     (promoted), chunks folded into already-represented files (absorbed), and value twins skipped.
/// </summary>
public sealed record ShareExtractResult(
    [property: Description("Candidates considered for sharing, ordered by score.")]
    IReadOnlyList<ShareCandidate> Candidates,
    [property: Description("Hashes that were promoted into the shared tier.")]
    IReadOnlyList<string> PromotedHashes)
{
    [Description("Number of candidates skipped because their values already exist in the shared tier.")]
    public int SkippedDuplicates { get; init; }
    [Description("Number of candidates folded into an already represented file.")]
    public int Absorbed { get; init; }
    [Description("Promotion failures and their project, hash, and reason.")]
    public IReadOnlyList<PromoteFailure> Failures { get; init; } = [];
}

/// <summary>Dedup index over the existing shared tier.</summary>
public sealed record SharedIndex(IReadOnlyList<string> Values, IReadOnlyList<string> Paths);
