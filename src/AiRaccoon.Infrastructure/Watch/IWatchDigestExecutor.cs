using AiRaccoon.Core.Ingestion;

namespace AiRaccoon.Infrastructure.Watch;

public interface IWatchDigestExecutor
{
    /// <summary>Digests one event; returns why the file was skipped, or null when it was indexed, unchanged, removed or excluded.</summary>
    Task<SkipReason?> DigestAsync(string projectId, string watchPath, string filePath, WatchEventKind kind,
        string? oldPath, CancellationToken cancellationToken = default);

    /// <summary>Whether the file's stamp says an earlier digest set it aside.</summary>
    Task<bool> WasSetAsideAsync(string projectId, string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Stamps the file skipped, so a scan queues it again only after a change; its chunks stay.
    ///     False when the file is gone.
    /// </summary>
    Task<bool> SetAsideAsync(string projectId, string filePath, DigestAttempt attempt,
        CancellationToken cancellationToken = default);
}
