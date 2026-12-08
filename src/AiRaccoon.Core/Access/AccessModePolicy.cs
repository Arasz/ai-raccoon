using AiRaccoon.Core.Projects;

namespace AiRaccoon.Core.Access;

/// <summary>
///     Mode resolution (FR-NM-2; docs/work/records/wip/features-native-memory/native-memory.feature): a per-project
///     setting overrides the global default (rw); modes live in the settings keys below.
/// </summary>
public static class AccessModePolicy
{
    public const string SettingKeyPrefix = "access.mode.";

    public const string GlobalSettingKey = "access.mode.global";

    /// <summary>The per-project mode key; the id segment folds at construction (air-merge P4 — see <see cref="Ingestion.IngestScopeKeys" />).</summary>
    public static string ProjectSettingKey(string projectId) => $"access.mode.project:{ProjectIdAliasMap.Default.Fold(projectId)}";

    /// <summary>
    ///     The pre-P4 spelling of the per-project key: the id embedded verbatim, unfolded.
    ///     Read-only legacy fallback for lookups (d-426 SHOULD-1 — the MCP choke folds only once
    ///     migrated, so a raw-spelling row would otherwise miss and fail open): nothing writes
    ///     this form anymore, <see cref="ProjectSettingKey" /> folds at construction.
    /// </summary>
    public static string LegacyProjectSettingKey(string projectId) => $"{SettingKeyPrefix}project:{projectId}";

    public static AccessMode Resolve(AccessMode? global, AccessMode? perProject) => perProject ?? global ?? AccessMode.Rw;

    public static bool Allows(AccessMode mode, AccessRequirement requirement) =>
        requirement switch
        {
            AccessRequirement.Read => true,
            AccessRequirement.Write => mode is AccessMode.Rw or AccessMode.Full,
            AccessRequirement.Destructive => mode == AccessMode.Full,
            _ => throw new ArgumentOutOfRangeException(nameof(requirement), requirement, null)
        };

    public static AccessMode RequiredFor(AccessRequirement requirement) =>
        requirement switch
        {
            AccessRequirement.Read => AccessMode.Ro,
            AccessRequirement.Write => AccessMode.Rw,
            AccessRequirement.Destructive => AccessMode.Full,
            _ => throw new ArgumentOutOfRangeException(nameof(requirement), requirement, null)
        };

    public static AccessMode? Parse(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "ro" => AccessMode.Ro,
            "rw" => AccessMode.Rw,
            "full" => AccessMode.Full,
            _ => null
        };

    public static string Serialize(AccessMode mode) =>
        mode switch
        {
            AccessMode.Ro => "ro",
            AccessMode.Rw => "rw",
            AccessMode.Full => "full",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
}
