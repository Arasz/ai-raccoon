using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Quiet mode's logging destination (owner ruling 2026-08-09, amended by ADR-0156 on 2026-12-05):
///     Warning and above go to one file beside the bank, nothing reaches stdout/stderr, and
///     <c>--log-level</c> / <c>AIRACCOON_LOG_LEVEL</c> lower the floor on request. No rotation (D5,
///     owner-approved) — the file accumulates across the installation's lifetime, since every
///     Hermes-spawned connection appends to the same path.
/// </summary>
internal static class QuietLogging
{
    private const string FileName = "quiet.log";

    internal static void Configure(ILoggingBuilder loggingBuilder, InfrastructureOptions options)
    {
        loggingBuilder.ClearProviders();
        loggingBuilder.SetMinimumLevel(options.LogLevel ?? LogLevelSetting.Default);
        // The file never rotates (D5), so a 10-second framework heartbeat is unbounded growth:
        // DefaultHttpClientFactory logs a cleanup cycle at Debug whether or not a client is used.
        loggingBuilder.AddFilter("Microsoft.Extensions.Http", LogLevel.Warning);
        loggingBuilder.AddProvider(new QuietFileLoggerProvider(LogFilePath(options)));
    }

    /// <summary>
    ///     The log file's path: beside the bank this installation already resolves, so a
    ///     quiet-mode process needs no second writable-directory convention.
    /// </summary>
    internal static string LogFilePath(InfrastructureOptions options) => Path.Combine(Path.GetDirectoryName(SqliteConnectionFactory.BankPathFor(options))!, FileName);
}
