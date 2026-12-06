using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>
///     Holds the bank sink's minimum level. The flusher refreshes it from settings, and the provider
///     reads it for each log check.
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
