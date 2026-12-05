using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>
///     The bank sink's current floor (ADR-0156 (c)). <see cref="LogFlusher" /> refreshes it once per
///     pass from <c>logs.minimum-level.global</c> and the provider reads it on every check, so the
///     bank sink's level can change without restarting — and, unlike the quiet-mode file log's level,
///     it is not fixed before the host starts.
/// </summary>
public sealed class LogLevelFloor
{
    private int _level = (int)LogLevel.Warning;

    /// <summary>Defaults to <see cref="LogLevel.Warning" />: Information is unrepresentable in the sink.</summary>
    public LogLevel Level
    {
        get => (LogLevel)Volatile.Read(ref _level);
        set => Volatile.Write(ref _level, (int)value);
    }
}
