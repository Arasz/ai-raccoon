using AiRaccoon.Infrastructure.Options;
using Microsoft.Extensions.Logging.Console;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Configures the web host's logging destination and level filters. The console's floor is
///     <c>--log-level</c> / <c>AIRACCOON_LOG_LEVEL</c> when either names one, and Warning otherwise.
/// </summary>
internal static class HostLogging
{
    internal static void Configure(ILoggingBuilder loggingBuilder, InfrastructureOptions options)
    {
        // A level the operator named applies to every destination, so a loud run can be quietened
        // without switching destination.
        if (options.LogLevel is { } level)
        {
            loggingBuilder.SetMinimumLevel(level);
        }

        ApplyConsoleFloor(loggingBuilder, options);

        // Sole surviving host is the web host: the floors always apply.
        loggingBuilder.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        loggingBuilder.AddFilter("ModelContextProtocol", LogLevel.Warning);
        loggingBuilder.AddCancelledRequestFilter();

        // A rule naming the bank provider outranks the minimum level above and in QuietLogging, so
        // --log-level never starves the sink; its own floor is logs.minimum-level.global.
        loggingBuilder.AddFilter<BankLogLoggerProvider>(null, LogLevel.Warning);

        if (options.Quiet)
        {
            QuietLogging.Configure(loggingBuilder, options);
            return;
        }

        loggingBuilder.AddConsole(static o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    }

    /// <summary>
    ///     The console's floor: the level a source named, else <see cref="LogLevelSetting.Default" />
    ///     (Warning). Scoped to the console provider on purpose — the bank sink, the EventSource
    ///     provider and a test's own provider keep the levels they configure.
    /// </summary>
    internal static void ApplyConsoleFloor(ILoggingBuilder loggingBuilder, InfrastructureOptions options) =>
        loggingBuilder.AddFilter<ConsoleLoggerProvider>(null, options.LogLevel ?? LogLevelSetting.Default);
}
