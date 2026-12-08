using AiRaccoon.Infrastructure.Options;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Configures the web host's logging destination and level filters. The console's floor is
///     <c>--log-level</c> / <c>AIRACCOON_LOG_LEVEL</c> when either names one, and Warning otherwise.
/// </summary>
internal static class HostLogging
{
    internal static void Configure(ILoggingBuilder loggingBuilder, InfrastructureOptions options)
    {
        // Warning unless the operator names a level: the console is a console, and the host's own
        // Information default put one HttpClient line per backend request in front of the operator.
        // A named level still applies, so a louder run stays available on request (ADR-0156, 2026-12-08).
        loggingBuilder.SetMinimumLevel(options.LogLevel ?? LogLevelSetting.Default);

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
}
