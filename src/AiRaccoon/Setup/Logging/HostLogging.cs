using AiRaccoon.Infrastructure.Options;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Configures the web host's logging destination and level filters.
/// </summary>
internal static class HostLogging
{
    internal static void Configure(ILoggingBuilder loggingBuilder, InfrastructureOptions options)
    {
        // A level the operator named applies to the console too, so a loud run can be quietened
        // without switching destination; an unnamed level leaves the host's own console default alone.
        if (options.LogLevel is { } level)
        {
            loggingBuilder.SetMinimumLevel(level);
        }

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
