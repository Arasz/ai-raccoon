namespace AiRaccoon.Setup.Logging;

/// <summary>
///     The console's level, and the quiet-mode file log's level under <c>--quiet</c>:
///     <c>--log-level</c>, then <c>AIRACCOON_LOG_LEVEL</c>, then <see cref="Default" />. The two
///     sources have one precedence rule.
/// </summary>
/// <remarks>
///     Neither source is the settings table, and neither can be: <see cref="PreHostLogging" /> runs
///     before any bank is read, so <c>logs.minimum-level.global</c> — the bank sink's own level, read
///     once per flush pass — is not available here. The two levels are independent on purpose; do not
///     "fix" this by reading a settings row.
/// </remarks>
public static class LogLevelSetting
{
    public const string OptionName = "--log-level";

    /// <summary>Read when the flag is absent. The repo's env prefix carries no underscore
    /// (<c>AIRACCOON_DB_PASSPHRASE</c>, <c>AIRACCOON_BITWARDEN_PROJECT_ID</c>).</summary>
    public const string EnvironmentVariable = "AIRACCOON_LOG_LEVEL";

    /// <summary>The console's floor, and the file log's floor under <c>--quiet</c>, when neither source names a level.</summary>
    public const LogLevel Default = LogLevel.Warning;

    /// <summary>
    ///     The level the flag or the environment variable names, or nothing when neither names one —
    ///     null means both destinations keep <see cref="Default" />. A source that names a value
    ///     which is not a defined level does not fall through to the next source: it is reported.
    /// </summary>
    public static LogLevelResolution Resolve(string? flag, string? environment) => Named(flag) ?? Named(environment) ?? LogLevelResolution.None;

    private static LogLevelResolution? Named(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var name = text.Trim();
        return Enum.TryParse<LogLevel>(name, ignoreCase: true, out var level) && Enum.IsDefined(level)
            ? new LogLevelResolution(level, null)
            : new LogLevelResolution(null, name);
    }
}

/// <summary>
///     What <see cref="LogLevelSetting.Resolve" /> found: a level, an unusable value to report, or
///     neither source naming one.
/// </summary>
public readonly record struct LogLevelResolution(LogLevel? Level, string? UnusableValue)
{
    public static readonly LogLevelResolution None = new(null, null);
}
