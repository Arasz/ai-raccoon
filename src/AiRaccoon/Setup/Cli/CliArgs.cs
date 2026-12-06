using AiRaccoon.Core.Setup;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using AiRaccoon.Setup.Cli.Options;
using AiRaccoon.Setup.Logging;

namespace AiRaccoon.Setup.Cli;

/// <summary>
///     The only type touching System.CommandLine: builds the verb-style config command tree
///     plus the launch-identity options, parses args, and renders help/errors/version. A verb
///     routes to ConfigCommands; no verb launches the MCP server. Secrets are never options.
/// </summary>
internal static class CliArgs
{
    private const string VersionOptionAction = "VersionOptionAction";

    /// <summary>
    ///     Shared with CliRendering, which re-parses the resolved command path plus
    ///     "--help" to render help for a recognised-but-incomplete command.
    /// </summary>
    internal static readonly ParserConfiguration ParserConfiguration = new() { EnablePosixBundling = true };

    /// <summary>Parses args; never writes anything (stdout stays reserved for the stdio protocol).</summary>
    internal static bool TryParse(string[] args, out CliInput? result)
    {
        var fullRoot = CliCommandTree.BuildFullRootCommand();
        var parseResult = fullRoot.Parse(args, ParserConfiguration);
        var errors = DistinctErrors(parseResult);
        var showHelp = parseResult.Action is HelpAction;
        var showVersion = parseResult.Action?.GetType().Name == VersionOptionAction;
        if (!showHelp && !showVersion && errors.Count > 0 && !ContainsVerb(args, fullRoot))
        {
            parseResult = CliCommandTree.BuildLaunchRootCommand().Parse(args, ParserConfiguration);
            errors = DistinctErrors(parseResult);
        }

        var commandPath = CommandPathOf(parseResult);
        var logLevel = ResolveLogLevel(parseResult, errors);
        var optionReadResult = ReadRootOptions(parseResult, logLevel.Level);
        if (!showHelp && !showVersion)
        {
            AppendTransportRemovalHint(args, errors);
        }

        if (optionReadResult.IsSuccess)
        {
            if (!showHelp && !showVersion)
            {
                AppendTransportRemovalRejection(args, errors, optionReadResult.Options);
            }

            result = new CliInput(optionReadResult.Options, commandPath, showHelp, showVersion, errors, parseResult)
            {
                NamesRemovedTransport = !showHelp && !showVersion && NamesRemovedTransport(optionReadResult.Options),
                NamesUnusableLogLevel = logLevel.UnusableValue is not null
            };
            return true;
        }

        result = new CliInput(RootCliOptions.Null, commandPath, showHelp, showVersion, [.. errors.Union(optionReadResult.Errors)], parseResult)
        {
            NamesUnusableLogLevel = logLevel.UnusableValue is not null
        };
        return false;
    }

    /// <summary>
    ///     ADR-0156's 2026-12-05 amendment: the quiet-mode file log's level is one resolution for the
    ///     whole run — <c>--log-level</c>, else <c>AIRACCOON_LOG_LEVEL</c>, else nothing (Warning is the
    ///     file's own floor). A source that names a value which is not a defined level is one usage line
    ///     and the run stops before it builds a host, so nothing is written.
    /// </summary>
    private static LogLevelResolution ResolveLogLevel(ParseResult parseResult, List<string> errors)
    {
        var resolution = LogLevelSetting.Resolve(
            parseResult.ReadOption<string?>(LogLevelSetting.OptionName, null, errors, requireTokens: false),
            Environment.GetEnvironmentVariable(LogLevelSetting.EnvironmentVariable));
        if (resolution.UnusableValue is { } unusable)
        {
            errors.Add($"Cannot parse '{unusable}' as {LogLevelSetting.OptionName}: expected trace|debug|information|warning|error|critical.");
        }

        return resolution;
    }

    /// <summary>
    ///     P1 CLI-surface removal: --transport is proxy|http only. When the raw args name a
    ///     removed value, append one stderr line (the run exits Usage.RemovedTransport, not
    ///     unparseable argv). Raw-args scan, so the hint does
    ///     not depend on how System.CommandLine bound the value — and keep-enum (ADR-0104) means
    ///     the members stay as parse-rejected values, so this scan is the mechanism, not a bridge
    ///     to a deletion.
    /// </summary>
    private static void AppendTransportRemovalHint(string[] args, List<string> errors)
    {
        if (TransportValue(args) is not { } value)
        {
            return;
        }

        if (string.Equals(value, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Hint: --transport stdio was removed; run bare '{ToolName.Command}' for the proxy or '{ToolName.Command} serve' for HTTP.");
        }
    }

    /// <summary>
    ///     Rejects removed values through the parsed enum (keep-enum, ADR-0104: Stdio/Https still
    ///     parse, so there is no coercion error to inherit): an explicit removed value adds one
    ///     line naming the allowed set. The raw spelling is echoed so --transport STDIO reads back
    ///     what was typed.
    /// </summary>
    private static void AppendTransportRemovalRejection(string[] args, List<string> errors, RootCliOptions options)
    {
        if (!NamesRemovedTransport(options))
        {
            return;
        }

        var raw = TransportValue(args) ?? options.Transport.ToString().ToLowerInvariant();
        errors.Add($"Cannot parse argument '{raw}' as --transport: expected proxy|http.");
    }

    private static bool NamesRemovedTransport(RootCliOptions options) => options is { IsTransportExplicit: true, Transport: McpTransport.Stdio or McpTransport.Https };

    /// <summary>
    ///     Raw --transport value, last occurrence wins (handles --transport v, --transport=v
    ///     and --transport:v, case-preserved for the rejection echo).
    /// </summary>
    private static string? TransportValue(string[] args)
    {
        string? value = null;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--transport=", StringComparison.Ordinal))
            {
                value = token["--transport=".Length..];
            }
            else if (token.StartsWith("--transport:", StringComparison.Ordinal))
            {
                value = token["--transport:".Length..];
            }
            else if (string.Equals(token, "--transport", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                var next = args[i + 1];
                if (!next.StartsWith("-", StringComparison.Ordinal))
                {
                    value = next;
                }
            }
        }

        return value;
    }

    /// <summary>
    ///     System.CommandLine 2.0.10 reports some parse errors (e.g. a missing required
    ///     argument) twice in one ParseResult.Errors — collapse to one message per distinct text
    ///     so nothing downstream has to.
    /// </summary>
    private static List<string> DistinctErrors(ParseResult parseResult) => [.. parseResult.Errors.Select(e => e.Message).Distinct(StringComparer.Ordinal)];

    /// <summary>
    ///     True when the args name a top-level verb. The verb and flag sets are read off the root
    ///     that was just parsed, so neither has to be kept in step with the tree by hand. A
    ///     value-taking option consumes the next token; a flag option (bool) never does — otherwise
    ///     `--quiet settings …` would hide the verb behind the flag and hand the launch-root
    ///     fallback a command path it already resolved (an unparseable exit instead of the verb's own).
    /// </summary>
    private static bool ContainsVerb(string[] args, Command root)
    {
        var verbs = root.Children.OfType<Command>()
            .SelectMany(command => command.Aliases.Append(command.Name))
            .ToHashSet(StringComparer.Ordinal);
        var flagOptions = root.Options
            .Where(option => option.ValueType == typeof(bool))
            .SelectMany(option => option.Aliases.Append(option.Name))
            .ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                if (!token.Contains('=') && !token.Contains(':') && !flagOptions.Contains(token))
                {
                    i++; // the option's value
                }

                continue;
            }

            if (token.StartsWith("-", StringComparison.Ordinal))
            {
                continue; // -h / -? / bundled short options
            }

            if (verbs.Contains(token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Full verb path from the root, excluding the root itself; empty = run the server.</summary>
    private static string[] CommandPathOf(ParseResult parseResult)
    {
        var path = new List<string>();
        for (var current = parseResult.CommandResult; current is not null; current = current.Parent as CommandResult)
        {
            path.Insert(0, current.Command.Name);
        }

        return path.Count <= 1 ? [] : [.. path.Skip(1)];
    }

    private static OptionReadResult<RootCliOptions> ReadRootOptions(ParseResult result, LogLevel? logLevel) =>
        result.ReadOptions((parseResult, collectedErrors) => new RootCliOptions
        {
            Transport = parseResult.ReadOption("--transport", DefaultOptions.Transport, collectedErrors),
            DataRoot = parseResult.ReadOption("--data-root", DefaultOptions.DataRoot, collectedErrors),
            InstallScope = parseResult.ReadOption("--install-scope", DefaultOptions.InstallScope, collectedErrors),
            Port = parseResult.ReadOption("--port", DefaultOptions.Port, collectedErrors),
            IsPortExplicit = parseResult.GetResult("--port") is OptionResult { Tokens.Count: > 0 },
            IsTransportExplicit = parseResult.GetResult("--transport") is OptionResult { Tokens.Count: > 0 },
            Quiet = parseResult.ReadOption("--quiet", false, collectedErrors, false),
            LogLevel = logLevel
        });
}
