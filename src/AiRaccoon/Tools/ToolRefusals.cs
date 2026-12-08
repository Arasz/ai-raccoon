using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Decisions;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Isolation;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Code;
using AiRaccoon.Core.Projects;
using AiRaccoon.Core.Setup;
using AiRaccoon.Core.Sync;
using AiRaccoon.Core.Watch;
using AiRaccoon.Decisions;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Observability;
using AiRaccoon.Setup.Logging;
using FluentValidation;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AiRaccoon.Tools;

/// <summary>
///     Turns an expected refusal into a normal error <see cref="CallToolResult" /> instead of an
///     escaping exception: the SDK's <c>McpServerImpl</c> logs Error on every exception a tool call
///     throws, <see cref="McpException" /> included. A cancelled call whose request connection is
///     still live is answered the same way (<c>cancelled</c>) rather than escaping to the SDK's
///     warn-level "request handler failed". Registered once as a CallToolFilter in McpServerSetup.ConfigureMcpTransport.
/// </summary>
internal static partial class ToolRefusals
{
    /// <summary>
    ///     The wire prefix for a call cancelled while its request connection was still live.
    ///     Kept out of <see cref="RefusalPrefixes" /> on purpose: <see cref="PrefixFor" /> matches
    ///     the exact type, so a table entry could not cover the <see cref="OperationCanceledException" />
    ///     hierarchy (notably <see cref="TaskCanceledException" />) — the filter catches the base
    ///     type explicitly instead. The doc-drift test concats this with the two tables above.
    /// </summary>
    internal const string CancelledPrefix = "cancelled";

    /// <summary>
    ///     The wire prefix for a transient SQLITE_BUSY (5) / SQLITE_LOCKED (6) — another writer holds
    ///     the bank's write lock past the busy timeout (WP12's write-lock convoy). Special-cased in
    ///     <see cref="Filter" /> rather than tabled in <see cref="RefusalPrefixes" /> because the
    ///     condition depends on <c>SqliteErrorCode</c>, not the exception type: the same
    ///     <c>SqliteException</c> also carries real faults (26, "file is not a database") that must
    ///     stay unmapped. The doc-drift test concats this with the two tables above.
    /// </summary>
    internal const string BankBusyPrefix = "bank-busy";

    /// <summary>
    ///     The wire prefix for a call that named a tool this server does not have. The SDK throws
    ///     <see cref="McpProtocolException" /> for a name it cannot resolve, and the MCP protocol
    ///     says a tool error belongs in the result (<c>CallToolResult.IsError</c>) where a model
    ///     can read it and call again — so the name is answered here, with the tool to call
    ///     instead when the name was renamed (ADR-0140).
    /// </summary>
    internal const string UnknownToolPrefix = "unknown-tool";

    /// <summary>The one table both <see cref="PrefixFor" /> and its tests read — no second hand-kept copy.</summary>
    internal static readonly IReadOnlyDictionary<Type, string> RefusalPrefixes = new Dictionary<Type, string>
    {
        [typeof(PathOutsideScopeException)] = "path-outside-scope",
        [typeof(PathNotFoundException)] = "path-not-found",
        [typeof(UnknownWorkspaceException)] = "unknown-workspace",
        [typeof(UnknownHashException)] = "unknown-hash",
        [typeof(NotAMemoryEntryException)] = "not-a-memory-entry",
        [typeof(UnsupportedSchemaVersionException)] = "schema-version-unsupported",
        [typeof(WatchDisabledException)] = "watching-disabled",
        [typeof(WatchOverlapException)] = "watch-overlap",
        [typeof(SyncNotConfiguredException)] = "sync-not-configured",
        [typeof(SyncAuthFailedException)] = "sync-auth-failed",
        [typeof(SyncConflictException)] = "sync-conflict",
        [typeof(SyncNetworkException)] = "sync-network",
        [typeof(SyncCorruptFileException)] = "sync-corrupt-file",
        [typeof(SyncTamperedRemoteException)] = "sync-tampered-remote",
        [typeof(AccessDeniedException)] = "access-denied",
        // ADR-0076: refuses every bank operation for the duration of a model migration.
        [typeof(ModelMigrationInProgressException)] = "model-migration-in-progress",
        [typeof(ContextOutsideProjectException)] = "context-outside-project",
        // ADR-0089 decision 3: a write to an id with no registry row and no existing rows.
        [typeof(UnregisteredProjectException)] = "project-not-registered",
        // Package E (D4 enforcement): a write named a dropped id — refused with the repair attribution.
        [typeof(RetiredProjectException)] = "project-retired",
        // get_project_id: no registered project has the exact name, or several do.
        [typeof(ProjectNotFoundException)] = "project-not-found",
        [typeof(ProjectNameAmbiguousException)] = "project-name-ambiguous",
        [typeof(ReservedProjectNameException)] = "reserved-name",
        // Package E2: the pull merged a same-alias-different-winner map row — a human must pick the winner.
        [typeof(SyncAliasConflictException)] = "sync-alias-conflict",
        // The install this process started from was replaced/removed under it (e.g. 'dotnet tool
        // update'); a plain InvalidOperationException still means the asset is genuinely missing
        // and stays unmapped (docs/reference/agent-memory-server.md Error shapes).
        [typeof(BundledModelInstallReplacedException)] = "embedding-install-replaced",
        // A configured code engine whose manifest/model files fail to load is a genuine
        // misconfiguration (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §12.2 H5):
        // refuse rather than silently degrade like the unconfigured case.
        [typeof(CodeEngineUnloadableException)] = "code-engine-unloadable",
        // Moved out of DirectThrowPrefixes by docs/adr/0065: the consent gate now lives in
        // ShareExtractService, so it raises a domain exception instead of a bare McpException.
        [typeof(ConfirmationRequiredException)] = "confirm-required",
        [typeof(ValidationException)] = "invalid-params",
        // The SDK's own argument marshaller (Microsoft.Extensions.AI.AIFunctionFactory) throws a
        // raw JsonException when a call's JSON shape doesn't match a parameter's declared type,
        // and a plain ArgumentException when a required parameter is missing; our guard clauses
        // throw ArgumentException/ArgumentNullException on a present-but-blank or null value.
        // ArgumentOutOfRangeException is deliberately absent — see PrefixFor.
        [typeof(JsonException)] = "invalid-argument",
        [typeof(ArgumentException)] = "invalid-argument",
        [typeof(ArgumentNullException)] = "invalid-argument"
    };

    /// <summary>
    ///     Wire prefixes thrown directly as a bare <see cref="McpException" /> message rather than
    ///     mapped from an exception type here (ToolGate.cs, MemoryTools.cs, ShareTools.cs,
    ///     PromotionTools.cs). Kept next to <see cref="RefusalPrefixes" /> so the doc-drift test's expected set stays code-derived.
    /// </summary>
    internal static readonly IReadOnlyCollection<string> DirectThrowPrefixes = ["invalid-params"];

    /// <summary>
    ///     The remedy clause appended to a mapped refusal whose own message names none — what an
    ///     agent relays to its human (F53). Access-denied is absent on purpose: MemoryAccessGuard,
    ///     its only raiser, builds the remedy into the exception message itself. Keys are prefixes
    ///     from <see cref="RefusalPrefixes" />; a prefix without an entry is refused unchanged.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> RefusalRemedies = new Dictionary<string, string>
    {
        ["path-outside-scope"] = $" Run '{ToolName.Command} settings security scope add <projectId|*> <path>' to allow it.",
        ["watching-disabled"] = $" Run '{ToolName.Command} settings watch enable <projectId|*> true' to enable it."
    };

    /// <summary>Expected refusals remain visible at Warning without being logged as errors.</summary>
    private static readonly HashSet<string> WarningPrefixes =
        ["sync-network", "sync-corrupt-file", "sync-tampered-remote", "unknown-hash", "embedding-install-replaced", "code-engine-unloadable", "bank-busy"];

    /// <summary>The decision tools' own refusal kinds, mapped by <see cref="DecisionRefusals" /> rather than by exception type.</summary>
    internal static IReadOnlyCollection<string> DecisionPrefixes => DecisionErrorKinds.All;

    /// <summary>The remedy clause for a refusal prefix, or empty when the prefix has none.</summary>
    internal static string RemedyFor(string prefix) => RefusalRemedies.GetValueOrDefault(prefix, "");

    /// <summary>
    ///     The wire prefix for a known refusal, or null when the exception is a genuine failure.
    ///     Matched on the exact type: ArgumentOutOfRangeException is how .NET reports our own index
    ///     arithmetic going wrong, so laundering it into "invalid-argument" would both mute
    ///     Error-level alerting and tell the caller to retry arguments that were never at fault.
    /// </summary>
    internal static string? PrefixFor(Exception exception) => RefusalPrefixes.GetValueOrDefault(exception.GetType());

    /// <summary>The log level for a refused prefix: <see cref="WarningPrefixes" /> log at Warning, everything else at Information.</summary>
    internal static LogLevel LevelFor(string prefix) => WarningPrefixes.Contains(prefix) ? LogLevel.Warning : LogLevel.Information;

    /// <summary>
    ///     The CallToolFilter: a protocol exception always rethrows; a cancellation (logged as a
    ///     timeout when the caller's own token is dead), a mapped refusal, a bare
    ///     <see cref="McpException" /> (already client-facing text) or any other failure becomes an error result.
    /// </summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            var started = Stopwatch.GetTimestamp();
            using var projectScope = BeginProjectScope(request);
            try
            {
                return await next(request, cancellationToken);
            }
            catch (McpProtocolException) when (IsUnknownTool(request))
            {
                // The SDK cannot resolve the name: the caller gets the name to call instead, or
                // the general unknown-tool message. A protocol error would leave it with a
                // JSON-RPC -32602 and nothing to act on (ADR-0140).
                return UnknownTool(request);
            }
            catch (McpProtocolException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Answered like the live-token case. The SDK's send of it throws on this dead token, and
                // CancelledRequestLogging drops the stack-trace warn that send logs — 914/915 is the record.
                LogTimedOut(request, Stopwatch.GetElapsedTime(started));
                return CancelledResult(request.Params?.Name ?? "");
            }
            catch (OperationCanceledException)
            {
                return Cancelled(request);
            }
            catch (Exception ex) when (DecisionTools.Names.Contains(request.Params?.Name ?? "")
                                       && DecisionRefusals.For(ex) is { } refusal)
            {
                // The decision tools refuse exactly as their HTTP routes do: one shared mapping.
                var refused = Refused(request, refusal.Text, refusal.Kind, LevelFor(refusal.Kind));
                refused.StructuredContent = JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["error"] = new JsonObject { ["kind"] = refusal.Kind, ["message"] = refusal.Message }
                });
                return refused;
            }
            catch (Exception ex) when (PrefixFor(ex) is { } prefix)
            {
                return Refused(request, $"{prefix}: {ex.Message}{RemedyFor(prefix)}", prefix, LevelFor(prefix));
            }
            catch (Exception ex) when (ex.IsBankBusy())
            {
                // Transient lock contention, not a crash: one friendly line with no exception
                // attached (the same shape ExtractionHostedService logs for this condition),
                // and a caller-visible retry instruction instead of EventId 912's raw type name.
                const string reason = "the bank is busy (another writer holds the lock); retry the call";
                return Refused(request, $"{BankBusyPrefix}: {reason}", $"{BankBusyPrefix}: {reason}",
                    LevelFor(BankBusyPrefix));
            }
            catch (McpException ex)
            {
                // Every prefix thrown directly as a bare McpException is a
                // user-input mistake, never an infrastructure fault. The message is already
                // client-visible over MCP, so logging it adds no new exposure — except a refused
                // query's text, which stays with its sender and logs as the fingerprint instead.
                // 5d511748's anti-flood property (no Exception object) is kept.
                var reason = ex is RefusedQueryException refused ? refused.RedactedMessage : ex.Message;
                return Refused(request, ex.Message, reason, LogLevel.Information);
            }
            catch (Exception ex)
            {
                // Nothing maps this, so it is a genuine failure — but letting it escape cost the
                // caller every clue: the SDK replaces it with "An error occurred invoking '<tool>'."
                // (docs/adr/0061). Answering here keeps the Error record the SDK used to produce,
                // which is why Unexpected logs at Error itself rather than relying on the rethrow.
                return Unexpected(request, ex);
            }
        };

    /// <summary>The logger every line of this filter is written through; null when the request carries no services.</summary>
    private static ILogger? CreateLogger(RequestContext<CallToolRequestParams> request) => request.Services?.GetService<ILoggerFactory>()?.CreateLogger("AiRaccoon.Tools.ToolRefusals");

    /// <summary>Names the call's projects to log lines written here, outside the tool's own activity.</summary>
    private static IDisposable? BeginProjectScope(RequestContext<CallToolRequestParams> request) =>
        CreateLogger(request)
            ?.BeginScope(new LogProjectScope(
                ToolTelemetry.BankProjectIds(request.Params.Name, request.Params.Arguments)));

    /// <summary>
    ///     What the caller is told about an exception nothing maps: the type, and nothing else. The
    ///     message stays server-side — a refusal's text is chosen for the caller, an unexpected
    ///     failure's is not, and may carry a bank path or a SQL fragment (docs/adr/0061).
    /// </summary>
    internal static string UnexpectedText(Exception exception) => $"unexpected-error: {exception.GetType().Name}";

    /// <summary>
    ///     Answers an unmapped exception instead of letting it escape, and logs it at Error itself:
    ///     the SDK produced that Error record only because the exception reached it, so catching
    ///     here without logging would trade eleven useless words for silence.
    /// </summary>
    private static CallToolResult Unexpected(RequestContext<CallToolRequestParams> request, Exception exception)
    {
        var logger = CreateLogger(request);
        if (logger is not null)
        {
            Log.ToolFailed(logger, request.Params.Name, exception.GetType().Name, exception);
        }

        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = UnexpectedText(exception) }]
        };
    }

    /// <summary>
    ///     Answers a cancellation with a live request connection: static text with the tool name —
    ///     the exception's own message is runtime-generic ("A task was canceled.") and adds nothing.
    ///     Same envelope as a refusal (single Information line, no exception attached), logged under
    ///     its own line so the 913 owner stays <c>ToolRefusals.cs</c> alone.
    /// </summary>
    private static CallToolResult Cancelled(RequestContext<CallToolRequestParams> request)
    {
        var toolName = request.Params.Name;
        const string reason = "request was cancelled";
        var logger = CreateLogger(request);
        if (logger is not null)
        {
            Log.ToolCancelled(logger, toolName, reason);
        }

        return CancelledResult(toolName);
    }

    private static CallToolResult CancelledResult(string toolName) =>
        new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = $"{CancelledPrefix}: tool '{toolName}' request was cancelled" }]
        };

    /// <summary>
    ///     Logs which call the caller gave up on, after how long, and how long its query was — the
    ///     generic "A task was canceled." never named either.
    /// </summary>
    private static void LogTimedOut(RequestContext<CallToolRequestParams> request, TimeSpan elapsed)
    {
        var logger = CreateLogger(request);
        if (logger is null)
        {
            return;
        }

        var name = request.Params.Name;
        var elapsedMs = (long)elapsed.TotalMilliseconds;
        if (request.Params.Arguments is { } arguments
            && arguments.TryGetValue("query", out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            // The length travels as a raw number (914's QueryLength), so log aggregation can filter
            // and aggregate on it — never as a pre-formatted clause in a structured field.
            Log.ToolTimedOut(logger, name, elapsedMs, value.GetString()!.Length);
        }
        else
        {
            Log.ToolTimedOutNoQuery(logger, name, elapsedMs);
        }
    }

    /// <summary>
    ///     Whether the call named a tool this server does not have: the SDK's protocol error for
    ///     such a name, and no other. A protocol error for a tool the server *does* have stays a
    ///     protocol error.
    /// </summary>
    private static bool IsUnknownTool(RequestContext<CallToolRequestParams> request)
    {
        var name = request.Params.Name;
        return !string.IsNullOrEmpty(name) && !UnknownToolGuidance.IsKnownTool(name);
    }

    private static CallToolResult UnknownTool(RequestContext<CallToolRequestParams> request)
    {
        var name = request.Params.Name;
        return Refused(request, UnknownToolGuidance.Message(name), UnknownToolGuidance.Reason(name), LogLevel.Information);
    }

    private static CallToolResult Refused(RequestContext<CallToolRequestParams> request, string message,
        string reason, LogLevel level)
    {
        var logger = CreateLogger(request);
        if (logger is null)
        {
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = message }] };
        }

        if (level == LogLevel.Warning)
        {
            Log.ToolRefusedAtWarning(logger, request.Params.Name, reason);
        }
        else
        {
            Log.ToolRefused(logger, request.Params.Name, reason);
        }

        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = message }] };
    }

    internal static partial class Log
    {
        [LoggerMessage(EventId = 910, Level = LogLevel.Information, Message = "\"{ToolName}\" refused: {Reason}")]
        public static partial void ToolRefused(ILogger logger, string toolName, string reason);

        [LoggerMessage(EventId = 911, Level = LogLevel.Warning, Message = "\"{ToolName}\" refused: {Reason}")]
        public static partial void ToolRefusedAtWarning(ILogger logger, string toolName, string reason);

        [LoggerMessage(EventId = 912, Level = LogLevel.Error, Message = "\"{ToolName}\" failed with an unmapped {ExceptionType}")]
        public static partial void ToolFailed(ILogger logger, string toolName, string exceptionType, Exception exception);

        [LoggerMessage(EventId = 913, Level = LogLevel.Information, Message = "\"{ToolName}\" cancelled: {Reason}")]
        public static partial void ToolCancelled(ILogger logger, string toolName, string reason);

        [LoggerMessage(EventId = 914, Level = LogLevel.Warning,
            Message = "\"{ToolName}\" timed out after {ElapsedMs} ms (query of {QueryLength} chars): the caller cancelled it")]
        public static partial void ToolTimedOut(ILogger logger, string toolName, long elapsedMs, long queryLength);

        [LoggerMessage(EventId = 915, Level = LogLevel.Warning,
            Message = "\"{ToolName}\" timed out after {ElapsedMs} ms: the caller cancelled it")]
        public static partial void ToolTimedOutNoQuery(ILogger logger, string toolName, long elapsedMs);
    }
}
