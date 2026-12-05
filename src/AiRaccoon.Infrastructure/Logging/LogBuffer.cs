using AiRaccoon.Core.EventPump;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>
///     The capped in-memory log pump the bank sink's provider enqueues into and
///     <see cref="LogFlusher" /> drains (ADR-0156 (c)). Beyond capacity an enqueue drops and counts the
///     drop, rather than blocking or growing.
/// </summary>
public interface ILogBuffer
{
    int Capacity { get; }

    /// <summary>Total entries ever accepted. Untouched by draining.</summary>
    long EnqueuedCount { get; }

    long DroppedCount { get; }

    /// <summary>Entries currently queued — the live fill, unlike the cumulative <see cref="DroppedCount" />.</summary>
    long QueuedCount { get; }

    /// <summary>False when the buffer was at capacity; the entry is dropped, not queued.</summary>
    bool TryEnqueue(LogEntry entry);

    /// <summary>Removes and returns up to <paramref name="budget" /> entries, FIFO; fewer when the pump is empty.</summary>
    IReadOnlyList<LogEntry> DrainUpTo(int budget);

    /// <summary>Changes the cap applied to future enqueues; already-queued entries are unaffected.</summary>
    void ApplyCapacity(int capacity);
}

/// <summary>
///     Thin adapter over the log topic's <see cref="EventPump{T}" />, the same shape as
///     <c>MeasurementBuffer</c>: every entry is distinct data, so this topic never coalesces. The
///     channel's fixed ceiling is <see cref="LogConfigKeys.MaxBufferCapacity" />; the effective cap an
///     operator sets is a runtime-mutable reservation ahead of it.
/// </summary>
/// <inheritdoc cref="ILogBuffer" />
public sealed class LogBuffer(int capacity) : ILogBuffer
{
    private readonly IEventPump<LogEntry> _pump =
        new EventPump<LogEntry>(new PumpTopic(LogConfigKeys.MaxBufferCapacity, capacity, false));

    private int _capacity = capacity;

    public int Capacity => Volatile.Read(ref _capacity);

    public long EnqueuedCount => _pump.EnqueuedCount;

    public long DroppedCount => _pump.DroppedCount;

    public long QueuedCount => _pump.QueuedCount;

    public bool TryEnqueue(LogEntry entry) => _pump.TryEnqueue(entry);

    public IReadOnlyList<LogEntry> DrainUpTo(int budget) => _pump.DrainUpTo(budget);

    public void ApplyCapacity(int capacity)
    {
        Volatile.Write(ref _capacity, capacity);
        _pump.ApplyCapacity(capacity);
    }
}
