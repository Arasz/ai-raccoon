using AiRaccoon.Infrastructure.Options;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Builds a logger for the three call sites that need one before a host/DI container exists
///     (OtlpExport.AddOtlpExport, ServeRunner.RunAsync, ObservabilityRunner.RunAsync) — same
///     destination decision as HostLogging.Configure, wrapped in a throwaway factory the caller
///     disposes.
/// </summary>
/// <remarks>
///     This runs before any bank is read, so the level is the one the CLI already resolved from
///     <c>--log-level</c>, then <c>AIRACCOON_LOG_LEVEL</c>, then Warning. A settings row can never
///     set it here — reading <c>logs.minimum-level.global</c> needs an open bank — and the bank
///     sink's own floor is read per flush pass instead. Do not "fix" this by reading the settings
///     table: the two levels are independent by design (ADR-0156).
/// </remarks>
internal static class PreHostLogging
{
    internal static Handle CreateLogger(string category, InfrastructureOptions options)
    {
        var factory = LoggerFactory.Create(b => HostLogging.Configure(b, options));
        return new Handle(factory, factory.CreateLogger(category));
    }

    internal readonly record struct Handle(ILoggerFactory Factory, ILogger Logger) : IDisposable
    {
        public void Dispose() => Factory.Dispose();
    }
}
