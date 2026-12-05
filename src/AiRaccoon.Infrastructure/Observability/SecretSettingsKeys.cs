using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Sync;

namespace AiRaccoon.Infrastructure.Observability;

/// <summary>
///     The one list of settings keys whose value is a secret (ADR-0156 (h)). The log sink's snapshot
///     body and its value scrub both read it, and any reader that prints settings — `logs dump`,
///     `doctor` — reads the same list instead of keeping a second one that drifts.
///     <para>
///         <c>embedding.apiKey</c> is the reason suffix matching is not enough: it ends in neither
///         "accessKey" nor "secretKey", so a name-suffix rule would print it.
///     </para>
/// </summary>
public static class SecretSettingsKeys
{
    public static readonly string[] All =
    [
        EmbeddingSettingsKeys.ApiKey,
        SyncSettingsKeys.AccessKey,
        SyncSettingsKeys.SecretKey,
        SyncSettingsKeys.ConnectionString
    ];

    private static readonly HashSet<string> Set = new(All, StringComparer.Ordinal);

    public static bool IsSecret(string key) => Set.Contains(key);
}
