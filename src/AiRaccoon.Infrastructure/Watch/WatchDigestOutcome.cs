using AiRaccoon.Core.Ingestion;

namespace AiRaccoon.Infrastructure.Watch;

/// <summary>
///     Result of one digest. <see cref="Skipped" /> is null when the file was indexed, unchanged, removed or excluded;
///     <see cref="WasDirectory" /> means the path was a directory, so no file was digested.
/// </summary>
public readonly record struct WatchDigestOutcome(SkipReason? Skipped, bool WasDirectory = false);
