namespace AiRaccoon.Observability;

/// <summary>
///     Owns the host's always-on <see cref="System.Diagnostics.ActivityListener" />, so a span —
///     and therefore <see cref="System.Diagnostics.Activity.Current" /> — exists wherever an
///     <see cref="System.Diagnostics.ActivitySource" /> is started (ADR-0156 (e)).
/// </summary>
public interface ITraceContext
{
    /// <summary>Installs the listener if this context does not already hold one. Safe to call repeatedly.</summary>
    void EnsureRegistered();
}
