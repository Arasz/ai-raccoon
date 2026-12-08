using System.CommandLine;
using AiRaccoon.Core.Setup;

namespace AiRaccoon.Setup.Cli.Render;

/// <summary>
///     Turns a parse result into CLI text: the Render loop (help/version/errors) plus the
///     shell-glob-expansion hint, which parses System.CommandLine error-message templates
///     pinned to 2.0.10 — on an SCL upgrade, update TryUnrecognizedToken/TryTypedArgumentToken.
/// </summary>
internal static class CliRendering
{
    /// <summary>
    ///     Renders help, version, or parse errors to the given writer; a shell-expanded '*'
    ///     target appends a quoting hint. Help/version defer to System.CommandLine's own
    ///     renderer via Invoke; parse errors are rendered here instead — System.CommandLine's
    ///     own Invoke()-driven error rendering double-prints some parse errors (e.g. a missing
    ///     required argument), so this is the one place that prints an error line, each message
    ///     exactly once. The optional <paramref name="cwdEntries" /> overrides the real
    ///     current-directory listing (tests only).
    /// </summary>
    internal static void Render(CliInput cliInput, StandardStreams streams, IReadOnlySet<string>? cwdEntries = null)
    {
        if (cliInput.ShowHelp || cliInput.ShowVersion)
        {
            cliInput.ParsedCliArgs.Invoke(new InvocationConfiguration { Output = streams.Error, Error = streams.Error });
            return;
        }

        foreach (var message in cliInput.Errors)
        {
            streams.WriteErrorLine(message);
        }

        if (cliInput.Errors.Count > 0 && GlobExpansionHint(cliInput, cwdEntries) is { } hint)
        {
            streams.WriteErrorLine(hint);
        }

        // A recognised verb whose own parse is incomplete (missing subcommand/argument, a bad
        // option value, ...) gets help for the command it got as far as, same as if the caller
        // had typed --help there themselves. docs/adr/0060 keeps an unrecognised verb out of this
        // branch on purpose: that case never resolves a CommandPath, so IsCommandInput is false
        // and it falls through with only its error — no help, no launch.
        if (cliInput.Errors.Count > 0 && cliInput.IsCommandInput)
        {
            RenderHelpForResolvedCommand(cliInput, streams);
        }
    }

    /// <summary>
    ///     Re-parses the resolved command path with --help appended, which System.CommandLine
    ///     always resolves to HelpAction with zero errors regardless of what was wrong — so this
    ///     renders the exact same help --help itself would, without re-implementing it and without
    ///     repeating the (already deduped) error text above via System.CommandLine's own
    ///     error+help combo, which prints the raw, undeduped errors (see the class doc comment).
    /// </summary>
    private static void RenderHelpForResolvedCommand(CliInput cliInput, StandardStreams streams)
    {
        var helpResult = CliCommandTree.BuildFullRootCommand()
            .Parse([.. cliInput.CommandPath, "--help"], CliArgs.ParserConfiguration);
        streams.WriteErrorLine("");
        helpResult.Invoke(new InvocationConfiguration { Output = streams.Error, Error = streams.Error });
    }

    /// <summary>
    ///     Detects a shell-expanded '*' target behind parse errors and returns a hint that
    ///     quotes the wildcard; null when the errors don't match the expansion signature.
    /// </summary>
    internal static string? GlobExpansionHint(CliInput result, IReadOnlySet<string>? cwdEntries = null)
    {
        if (result.Errors.Count == 0)
        {
            return null;
        }

        cwdEntries ??= CurrentDirectoryEntries();

        var unrecognized = new List<string>();
        string? typedToken = null;
        foreach (var error in result.Errors)
        {
            if (TryUnrecognizedToken(error, out var token))
            {
                unrecognized.Add(token);
            }
            else if (typedToken is null && TryTypedArgumentToken(error, out var typed))
            {
                typedToken = typed;
            }
        }

        var cwdHits = unrecognized.Count(token => cwdEntries.Contains(token));
        var expanded =
            cwdHits >= 1 && cwdHits >= unrecognized.Count - 1 ||
            typedToken is not null && cwdEntries.Contains(typedToken) && unrecognized.Count >= 1;
        if (!expanded)
        {
            return null;
        }

        var nonCwdTokens = unrecognized.Where(token => !cwdEntries.Contains(token)).ToArray();
        if (result.CommandPath.Length >= 1 && nonCwdTokens.Length == 1)
        {
            return
                $"Hint: '*' was expanded by your shell into the files of this directory — quote it to target all projects, e.g.:\n  {ToolName.Command} {string.Join(' ', result.CommandPath)} '*' {nonCwdTokens[0]}";
        }

        return "Hint: '*' may have been expanded by your shell into the files of this directory — quote it as '*' to target all projects.";
    }

    private static IReadOnlySet<string> CurrentDirectoryEntries() =>
        Directory.GetFileSystemEntries(".")
            .Select(Path.GetFileName)
            .Where(static n => n is not null)
            .Select(static n => n!)
            .ToHashSet(StringComparer.Ordinal);

    private static bool TryUnrecognizedToken(string message, out string token)
    {
        const string prefix = "Unrecognized command or argument '";
        if (message.StartsWith(prefix, StringComparison.Ordinal) && message.EndsWith("'.", StringComparison.Ordinal))
        {
            token = message[prefix.Length..^2];
            return true;
        }

        token = "";
        return false;
    }

    private static bool TryTypedArgumentToken(string message, out string token)
    {
        token = "";
        if (!message.Contains("as expected type 'System.Boolean'", StringComparison.Ordinal) &&
            !message.Contains("as expected type 'System.Int32'", StringComparison.Ordinal))
        {
            return false;
        }

        const string prefix = "Cannot parse argument '";
        var start = message.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        start += prefix.Length;
        var end = message.IndexOf('\'', start);
        if (end < 0)
        {
            return false;
        }

        token = message[start..end];
        return true;
    }
}
