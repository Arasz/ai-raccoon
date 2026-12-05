using AiRaccoon.Observability;

namespace AiRaccoon.Tests.Unit.Observability;

/// <summary>
///     The one <see cref="TraceContext" /> a test process shares. Listener registration is
///     process-global, so a per-test instance would let a sibling test's listener answer a "null
///     with no listener" assertion — the proof would become order-dependent instead of load-bearing.
/// </summary>
internal static class SharedTraceContext
{
    private static readonly TraceContext Shared = new();

    /// <summary>The shared context, registered on first use the way a host's DI singleton is.</summary>
    public static TraceContext Current
    {
        get
        {
            Shared.EnsureRegistered();
            return Shared;
        }
    }
}
