using System.ComponentModel;
using System.Text.Json.Serialization;
using AiRaccoon.Core.Ingestion;

namespace AiRaccoon.Core.Watch;

/// <summary>Live watch status states (docs/plans/file-watcher-implementation.md D4).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WatchState
{
    Scanning,
    Healthy,
    Retrying,
    Stopped
}

/// <summary>
///     Live view of one registered watch: state, last error, last sync, and the files its digests
///     skipped — <see cref="SkippedCount" /> is exact, <see cref="Skipped" /> the first
///     <see cref="MaxListedSkips" /> by path (runtime-only, not persisted).
/// </summary>
public sealed record WatchStatus(
    [property: Description("Project id that owns this watch.")]
    string ProjectId,
    [property: Description("Registered absolute path of the watched file or directory.")]
    string Path,
    [property: Description("Current watch state: scanning, healthy, retrying, or stopped.")]
    WatchState State,
    [property: Description("Most recent watch error, when one occurred.")]
    string? LastError = null,
    [property: Description("Time of the most recent successful sync, when available.")]
    DateTimeOffset? LastSync = null,
    [property: Description("Exact number of files skipped by this watch.")]
    int SkippedCount = 0,
    IReadOnlyList<SkippedFile>? Skipped = null)
{
    /// <summary>How many skipped files a status lists.</summary>
    public const int MaxListedSkips = 20;

    [Description("Up to 20 skipped files, with the reason for each skip.")]
    public IReadOnlyList<SkippedFile> Skipped { get; init; } = Skipped ?? [];

    /// <summary>Value equality, comparing <see cref="Skipped" /> element by element.</summary>
    public bool Equals(WatchStatus? other) =>
        other is not null
        && ProjectId == other.ProjectId
        && Path == other.Path
        && State == other.State
        && LastError == other.LastError
        && LastSync == other.LastSync
        && SkippedCount == other.SkippedCount
        && Skipped.SequenceEqual(other.Skipped);

    public override int GetHashCode() => HashCode.Combine(ProjectId, Path, State, LastError, LastSync, SkippedCount);
}

/// <summary>A file a watch digest indexed nothing for, and why.</summary>
public sealed record SkippedFile(
    [property: Description("Path of the file that the watch did not index.")] string Path,
    [property: Description("Reason the file was skipped.")] SkipReason Reason);
