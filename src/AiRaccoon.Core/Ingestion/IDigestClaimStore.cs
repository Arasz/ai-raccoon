namespace AiRaccoon.Core.Ingestion;

/// <summary>
///     The right to read and chunk one path, so two processes that see the same change read the file
///     once. Separate from the memory port on purpose: it is a watch-digest concern, and the memory
///     port has a member budget it must not grow.
/// </summary>
public interface IDigestClaimStore
{
    /// <summary>
    ///     Takes the claim. False means a live holder owns the path and this caller must not read it.
    ///     A claim older than the stale window is taken over, so a crashed holder never blocks the path.
    /// </summary>
    Task<bool> TryClaimDigestAsync(string projectId, string path, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Gives the claim back; safe on a path this caller no longer owns. False means the release
    ///     itself failed, so the caller must not go on as if it were free.
    /// </summary>
    Task<bool> ReleaseDigestClaimAsync(string projectId, string path, CancellationToken cancellationToken = default);
}
