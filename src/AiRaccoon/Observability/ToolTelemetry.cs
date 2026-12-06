using System.Text.Json;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.Projects;
using AiRaccoon.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AiRaccoon.Observability;

/// <summary>
///     The one place a tool call is timed, traced and counted: a CallToolFilter registered inside
///     <see cref="ToolRefusals" /> so it can observe the original exception.
/// </summary>
internal static class ToolTelemetry
{
    /// <summary>Counter project id for a refused call — bounded, so a refused caller cannot mint a series per id it invents.</summary>
    internal const string RefusedProjectId = "refused";

    /// <summary>Counter project id for the one tool that names several projects at once.</summary>
    internal const string MultiProjectId = "multi";

    /// <summary>Span and counter project id for the one tool whose project id is optional.</summary>
    internal const string AllProjectsId = "all";

    /// <summary>Counter and span project id for the tools that mint or look up an id — the caller names no project.</summary>
    internal const string NoProjectId = "none";

    private const string ProjectIdArgument = "projectId";
    private const string ProjectIdsArgument = "projectIds";

    /// <summary>
    ///     Tools whose project id is not a plain <c>projectId</c> string. Every other tool takes the
    ///     default projection; <c>ToolTelemetryProjectionTests</c> derives both halves from the
    ///     registered tools so a rename or a new shape cannot pass unnoticed.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Func<IDictionary<string, JsonElement>?, ToolProject>>
        Projections = new Dictionary<string, Func<IDictionary<string, JsonElement>?, ToolProject>>(StringComparer.Ordinal)
        {
            [ToolNames.GetMemoriesSharingRanking] = static arguments => new ToolProject(Text(arguments, ProjectIdArgument) ?? AllProjectsId, null),
            [ToolNames.TriggerMemorySharing] = static arguments => new ToolProject(JoinedText(arguments, ProjectIdsArgument), MultiProjectId),
            [ToolNames.SaveProjectIdToken] = static _ => new ToolProject(NoProjectId, null),
            [ToolNames.GetProjectId] = static _ => new ToolProject(NoProjectId, null)
        };

    /// <summary>The filter: every call to every registered tool, present and future, passes through it.</summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            var metrics = request.Services?.GetService<ToolCallMetrics>();
            var recorder = request.Services?.GetService<IMeasurementRecorder>();
            var timeProvider = request.Services?.GetService<TimeProvider>();
            var requestContext = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
            return metrics is null
                ? await next(request, cancellationToken)
                : await RecordAsync(metrics, request.Params.Name, request.Params.Arguments, token => next(request, token), cancellationToken, recorder, timeProvider, requestContext);
        };

    /// <summary>
    ///     Times one invocation and records it once it has returned — success only after the result
    ///     exists, so a failure while producing it counts as an error. <paramref name="recorder" /> is
    ///     optional; when it is absent, no tool-level measurement is recorded.
    /// </summary>
    internal static async ValueTask<CallToolResult> RecordAsync(ToolCallMetrics metrics, string toolName,
        IDictionary<string, JsonElement>? arguments,
        Func<CancellationToken, ValueTask<CallToolResult>> next, CancellationToken cancellationToken,
        IMeasurementRecorder? recorder = null, TimeProvider? timeProvider = null, HttpContext? requestContext = null)
    {
        var project = ProjectFor(toolName, arguments);
        var bankProjectIds = BankProjectIds(project, arguments);
        var bankProjectId = string.Join(',', bankProjectIds);
        using var activity = new ToolExecutionActivity(metrics, toolName, project.SpanId, project.MetricId, recorder,
            timeProvider, bankProjectId, requestContext, bankProjectIds);
        try
        {
            var result = await next(cancellationToken);
            activity.RecordInvocation();
            return result;
        }
        catch (Exception exception)
        {
            activity.RecordError(exception, Refused(exception) ? RefusedProjectId : null);
            throw;
        }
    }

    /// <summary>The folded project ids one call names, as the bank stores them.</summary>
    internal static string[] BankProjectIds(string toolName, IDictionary<string, JsonElement>? arguments) =>
        BankProjectIds(ProjectFor(toolName, arguments), arguments);

    private static string[] BankProjectIds(ToolProject project, IDictionary<string, JsonElement>? arguments)
    {
        var aliasMap = ProjectIdAliasMap.Default;
        return project.MetricId == MultiProjectId
            ? FoldEach(arguments, ProjectIdsArgument, aliasMap)
            : [aliasMap.Fold(project.SpanId)];
    }

    /// <summary>The project ids this call names: the span keeps what the caller sent, the counter keeps a bounded value.</summary>
    internal static ToolProject ProjectFor(string toolName, IDictionary<string, JsonElement>? arguments) =>
        Projections.TryGetValue(toolName, out var projection)
            ? projection(arguments)
            : new ToolProject(Text(arguments, ProjectIdArgument) ?? "", null);

    /// <summary>
    ///     A refusal is what <see cref="ToolRefusals" /> already calls one — no second list of what
    ///     counts — plus a live-connection cancellation, which <c>ToolRefusals</c> answers the same
    ///     way, so the counter stays bounded.
    ///     <see cref="ToolRefusals.PrefixFor" /> itself stays exact-type.
    /// </summary>
    private static bool Refused(Exception exception) => ToolRefusals.PrefixFor(exception) is not null || exception is McpException || exception is OperationCanceledException;

    private static string? Text(IDictionary<string, JsonElement>? arguments, string name) =>
        arguments?.TryGetValue(name, out var value) == true && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Folds each original project id before the multi-project bank value is joined.</summary>
    private static string[] FoldEach(IDictionary<string, JsonElement>? arguments, string name, ProjectIdAliasMap map) =>
        arguments?.TryGetValue(name, out var value) == true && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(static element => element.ValueKind == JsonValueKind.String)
                .Select(element => map.Fold(element.GetString()!)).ToArray()
            : [];

    private static string JoinedText(IDictionary<string, JsonElement>? arguments, string name) =>
        arguments?.TryGetValue(name, out var value) == true && value.ValueKind == JsonValueKind.Array
            ? string.Join(",", value.EnumerateArray()
                .Where(static element => element.ValueKind == JsonValueKind.String)
                .Select(static element => element.GetString()))
            : "";

    /// <summary>SpanId is what the caller sent; MetricId is the bounded value, or null to reuse SpanId.</summary>
    internal readonly record struct ToolProject(string SpanId, string? MetricId);
}
