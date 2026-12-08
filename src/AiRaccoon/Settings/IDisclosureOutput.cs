namespace AiRaccoon.Settings;

/// <summary>
///     A line the operator is owed whatever level is configured: what this command did, or left
///     running. A disclosure is not a log record, so it never travels through the logging pipeline
///     and no console floor, <c>--log-level</c> or quiet-mode file floor can hide it (ADR-0156
///     amendment, 2026-12-08).
/// </summary>
internal interface IDisclosureOutput
{
    void WriteLine(string line);
}
