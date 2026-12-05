using System.Diagnostics;

namespace AiRaccoon.Observability;

/// <summary>
///     The listener ADR-0156 (e) needs: <see cref="ActivitySource.StartActivity" /> returns null when
///     nothing samples the source, so without it <see cref="Activity.Current" /> is null wherever a
///     tool runs and every trace id is silently null. Registered as a DI singleton and taken by
///     <see cref="ToolCallMetrics" />, so it exists wherever the source does, and its disposal
///     removes the listener with the host.
/// </summary>
public sealed class TraceContext : ITraceContext, IDisposable
{
    private readonly Lock _gate = new();
    private ActivityListener? _listener;

    /// <inheritdoc />
    public void EnsureRegistered()
    {
        lock (_gate)
        {
            _listener ??= Register();
        }
    }

    public void Dispose() => Reset();

    /// <summary>Deregisters the listener, so a test can prove the listener is load-bearing.</summary>
    internal void Reset()
    {
        lock (_gate)
        {
            _listener?.Dispose();
            _listener = null;
        }
    }

    /// <summary>Whether this instance owns a registered listener — read under the registering lock.</summary>
    internal bool IsRegistered
    {
        get
        {
            lock (_gate)
            {
                return _listener is not null;
            }
        }
    }

    private static ActivityListener Register()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope,
            Sample = Sample,
            SampleUsingParentId = SampleUsingParentId
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static ActivitySamplingResult Sample(ref ActivityCreationOptions<ActivityContext> options) =>
        ActivitySamplingResult.AllDataAndRecorded;

    private static ActivitySamplingResult SampleUsingParentId(ref ActivityCreationOptions<string> options) =>
        ActivitySamplingResult.AllDataAndRecorded;
}
