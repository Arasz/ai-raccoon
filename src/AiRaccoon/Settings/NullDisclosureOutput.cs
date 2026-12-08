namespace AiRaccoon.Settings;

/// <summary>
///     Writes no disclosure: <c>--quiet</c> asks for a silent stderr, and that is a destination rather
///     than a level. The disclosure is still never a log record, so no level setting can hide it
///     (ADR-0156 amendment, 2026-12-08).
/// </summary>
internal sealed class NullDisclosureOutput : IDisclosureOutput
{
    public void WriteLine(string line)
    {
    }
}
