namespace AiRaccoon.Core.Memory.QueryGuard;

/// <summary>
///     What the guard decided, and what shadow mode suppressed. `Shadowed` is non-null only when
///     shadow mode turned a real verdict into Clean — Core does not log (it holds no logging
///     dependency, and that is the layering rule), so the caller reports it.
/// </summary>
public sealed record QueryGuardOutcome(QueryGuardVerdict Verdict, QueryGuardVerdict? Shadowed = null);

/// <summary>The read-path query guard, reachable without going through MCP (docs/adr/0065).</summary>
public interface IQueryGuardService
{
    Task<QueryGuardOutcome> EvaluateAsync(string projectId, string query, CancellationToken cancellationToken = default);
}

/// <summary>
///     The tiered read-path guard (docs/adr/0040), lifted out of `MemoryTools`
///     where it read its own settings inside the tools file and no other caller could reach it.
///     <para>
///         Disabled makes one settings-store call and returns Clean untouched — byte-identical to no
///         guard at all. The regex policy returns Warn or Refuse, or Clean. Shadow mode returns
///         Clean and preserves the suppressed verdict for the caller.
///     </para>
/// </summary>
public sealed class QueryGuardService(ISettingsStore settings) : IQueryGuardService
{
    /// <summary>Covers every queryGuard.* key this service reads (docs/plans/2026-08-16-bank-open-cost-implementation.md WP2).</summary>
    private const string SettingsPrefix = "queryGuard.";

    public async Task<QueryGuardOutcome> EvaluateAsync(string projectId, string query,
        CancellationToken cancellationToken = default)
    {
        var values = await settings.GetSettingsByPrefixAsync(SettingsPrefix, cancellationToken);

        var enabled = QueryGuardConfigKeys.ParseEnabled(values.GetValueOrDefault(QueryGuardConfigKeys.EnabledGlobal));
        if (!enabled)
        {
            return new QueryGuardOutcome(QueryGuardVerdict.Clean);
        }

        var verdict = QueryGuardPolicy.Evaluate(query);
        if (verdict.Tier == QueryGuardTier.Clean)
        {
            return new QueryGuardOutcome(verdict);
        }

        var shadow = QueryGuardConfigKeys.ParseShadow(values.GetValueOrDefault(QueryGuardConfigKeys.ShadowGlobal));
        return shadow
            ? new QueryGuardOutcome(QueryGuardVerdict.Clean, verdict)
            : new QueryGuardOutcome(verdict);
    }
}
