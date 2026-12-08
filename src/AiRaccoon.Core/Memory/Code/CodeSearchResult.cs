using System.ComponentModel;

namespace AiRaccoon.Core.Memory.Code;

/// <summary>One code_entries chunk hit. Ranking is max-normalized per response, like MemorySearchResult (rank 1 == 1.0).</summary>
public sealed record CodeSearchResult(
    [property: Description("Content hash of the matching code chunk.")] string Hash,
    [property: Description("Normalized rank score for this result within the response.")] double Ranking,
    [property: Description("Path of the source file.")] string Path,
    [property: Description("Code excerpt returned for the match.")] string Snippet,
    [property: Description("First source line in the code chunk.")] int LineStart,
    [property: Description("Last source line in the code chunk.")] int LineEnd);
