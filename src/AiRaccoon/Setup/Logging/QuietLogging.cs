using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;

namespace AiRaccoon.Setup.Logging;

/// <summary>
///     Writes warning-and-higher records to one file beside the bank. The configured log level can
///     lower the floor, and the file does not rotate.
/// </summary>
internal static class QuietLogging
{
    private const string FileName = "quiet.log";

    internal static void Configure(ILoggingBuilder loggingBuilder, InfrastructureOptions options)
    {
        loggingBuilder.ClearProviders();
        loggingBuilder.SetMinimumLevel(options.LogLevel ?? LogLevelSetting.Default);
        // Suppress the unused-client cleanup heartbeat to limit growth in the non-rotating file.
        loggingBuilder.AddFilter("Microsoft.Extensions.Http", LogLevel.Warning);
        loggingBuilder.AddProvider(new QuietFileLoggerProvider(LogFilePath(options)));
    }

    /// <summary>
    ///     The log file's path: beside the bank this installation already resolves, so a
    ///     quiet-mode process needs no second writable-directory convention.
    /// </summary>
    internal static string LogFilePath(InfrastructureOptions options) => Path.Combine(Path.GetDirectoryName(SqliteConnectionFactory.BankPathFor(options))!, FileName);
}
