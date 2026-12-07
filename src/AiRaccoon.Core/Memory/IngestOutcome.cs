using System.ComponentModel;
using System.Text.Json.Serialization;

namespace AiRaccoon.Core.Memory;

/// <summary>What an ingest call reached: one file, or a directory tree.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IngestTarget>))]
public enum IngestTarget
{
    [JsonStringEnumMemberName("file")] File,

    [JsonStringEnumMemberName("directory")]
    Directory
}

/// <summary>The result of an ingest: the target kind and how many files it indexed.</summary>
public sealed record IngestOutcome(
    [property: Description("file when the path was one file, directory when it was a directory tree.")]
    IngestTarget Target,
    [property: Description("For a file: 1 when it was indexed, 0 when it was unchanged, hidden or skipped. For a directory: the number of files indexed; unchanged files count 0.")]
    int Count);
