using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Decisions;
using AiRaccoon.Decisions;
using JetBrains.Annotations;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tools over IDecisionService, one per decision HTTP route, sharing its requests and refusals.</summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class DecisionTools(IDecisionService service, IToolGate gate)
{
    private const string ProjectIdText = "Required project id; decision tools never infer it from the working directory.";
    private const string TaskIdText = "The registered task this change belongs to.";
    private const string SessionIdText = "Your actual session id.";
    private const string RequestIdText = "A unique id for this command; resending the same command with it replays the first result.";
    private const string ActorText = "Who made the change; defaults to the session id. Recorded, never used for access.";

    /// <summary>
    ///     The SDK's options with the decision enums' snake_case converters ahead of its own enum converter, which
    ///     would otherwise win over the types' attributes and refuse <c>depends_on</c>. Nulls are written, because
    ///     the output schema lists nullable properties as required.
    /// </summary>
    internal static JsonSerializerOptions SerializerOptions { get; } = CreateSerializerOptions();

    /// <summary>The decision tool names, read from this class's tool attributes.</summary>
    internal static IReadOnlySet<string> Names { get; } = typeof(DecisionTools).GetMethods()
        .Select(static method => method.GetCustomAttributes(typeof(McpServerToolAttribute), false).OfType<McpServerToolAttribute>().SingleOrDefault()?.Name)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>Each decision tool's argument names, read from its method's parameters.</summary>
    private static IReadOnlyDictionary<string, IReadOnlySet<string>> Arguments { get; } = typeof(DecisionTools).GetMethods()
        .Select(static method => (Method: method, method.GetCustomAttribute<McpServerToolAttribute>(false)?.Name))
        .Where(static tool => tool.Name is not null)
        .ToDictionary(static tool => tool.Name!, static IReadOnlySet<string> (tool) => tool.Method.GetParameters()
                .Where(static parameter => parameter.ParameterType != typeof(CancellationToken))
                .Select(static parameter => parameter.Name!)
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };
        options.Converters.Insert(0, new DecisionEnumConverter<DecisionEdgeKind>());
        options.Converters.Insert(0, new DecisionEnumConverter<DecisionStatus>());
        options.Converters.Insert(0, new DecisionEnumConverter<DecisionDirection>());
        options.MakeReadOnly();
        return options;
    }

    /// <summary>
    ///     The CallToolFilter that refuses a decision tool call naming an argument the tool does not take, as the
    ///     HTTP routes refuse an unknown body field, instead of letting the SDK drop it.
    /// </summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> UnknownArgumentFilter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, cancellationToken) =>
        {
            if (request.Params is { Arguments: { } arguments } call
                && Arguments.TryGetValue(call.Name, out var declared)
                && arguments.Keys.FirstOrDefault(name => !declared.Contains(name)) is { } unknown)
            {
                throw new ArgumentException($"{call.Name} does not take '{unknown}'; its arguments are {string.Join(", ", declared)}.");
            }

            return next(request, cancellationToken);
        };

    [McpServerTool(Name = ToolNames.RegisterDecisionTask, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description("Why: open a task before recording decisions against it. How: task metadata is immutable once registered. Effect: a task the decision tools accept.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionTask>>> RegisterTask(
        [Description(ProjectIdText)] string projectId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("Short task title.")] string title,
        [Description("Optional link to the task in a tracker.")]
        string? sourceRef = null,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.RegisterDecisionTask, cancellationToken);
        var result = await new RegisterTaskRequest(taskId, sessionId, requestId, title, sourceRef, actor).SendAsync(service, canonical, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.RecordDecision, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: capture a decision under a registered task. How: register the task first; it starts proposed or accepted — " +
        "rejected, deprecated and superseded come from transition_decision or supersede_decision — and is amended, never " +
        "edited. Effect: a new decision at version 1.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionVersion>>> Record(
        [Description(ProjectIdText)] string projectId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("Short decision title.")] string title,
        [Description("Decision category, e.g. architecture.")]
        string category,
        [Description("The situation the decision answers.")]
        string scenario,
        [Description("What was decided.")] string outcome,
        [Description("Why it was decided.")] string reasoning,
        [Description("Initial status: proposed (default) or accepted.")]
        DecisionStatus status = DecisionStatus.Proposed,
        [Description("Confidence from 0 to 1.")]
        double? confidence = null,
        [Description("Who made the decision.")]
        string? maker = null,
        [Description("Alternatives considered (up to 20).")]
        IReadOnlyList<string>? alternatives = null,
        [Description("Expected consequences (up to 20).")]
        IReadOnlyList<string>? consequences = null,
        [Description("Evidence sources (up to 20), each with uri and description.")]
        IReadOnlyList<DecisionSource>? sources = null,
        [Description("When the decision starts to apply (ISO 8601).")]
        DateTimeOffset? validFrom = null,
        [Description("When the decision stops applying (ISO 8601).")]
        DateTimeOffset? validUntil = null,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.RecordDecision, cancellationToken);
        var result = await new RecordRequest(taskId, sessionId, requestId, title, category, scenario, outcome, reasoning, status, confidence, maker,
            alternatives, consequences, sources, validFrom, validUntil, actor).SendAsync(service, canonical, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.AmendDecision, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description("Why: revise a decision's wording without changing its identity. How: expectedVersion must be the version you read. Effect: a new version with the same id and status.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionVersion>>> Amend(
        [Description(ProjectIdText)] string projectId,
        [Description("The decision to amend.")]
        string decisionId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("The version you last read.")]
        int expectedVersion,
        [Description("Why the content changes.")]
        string changeReason,
        [Description("The complete replacement content, optional fields included.")]
        DecisionContent content,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.AmendDecision, cancellationToken);
        var result = await new AmendRequest(taskId, sessionId, requestId, expectedVersion, changeReason, content, actor)
            .SendAsync(service, canonical, decisionId, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.TransitionDecision, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: accept, reject or deprecate a decision. How: accepted and rejected follow proposed, deprecated follows " +
        "accepted; superseded is refused — supersede_decision records it with its edge — and proposed is never a target. " +
        "Effect: the new status, recorded with its reason.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionVersion>>> Transition(
        [Description(ProjectIdText)] string projectId,
        [Description("The decision to transition.")]
        string decisionId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("The version you last read.")]
        int expectedVersion,
        [Description("accepted, rejected or deprecated.")]
        DecisionStatus targetStatus,
        [Description("Why the status changes.")]
        string changeReason,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.TransitionDecision, cancellationToken);
        var result = await new TransitionRequest(taskId, sessionId, requestId, expectedVersion, targetStatus, changeReason, actor)
            .SendAsync(service, canonical, decisionId, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.SupersedeDecision, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: replace an accepted decision with a newer one. How: both must be accepted and both versions must match. Effect: the old decision becomes superseded and a permanent edge links them.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionSupersession>>> Supersede(
        [Description(ProjectIdText)] string projectId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("The accepted decision that replaces the other.")]
        string replacementId,
        [Description("The accepted decision being replaced.")]
        string replacedId,
        [Description("The replacement's version you last read.")]
        int expectedReplacementVersion,
        [Description("The replaced decision's version you last read.")]
        int expectedReplacedVersion,
        [Description("Why it is replaced.")] string reason,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.SupersedeDecision, cancellationToken);
        var result = await new SupersedeRequest(taskId, sessionId, requestId, replacementId, replacedId, expectedReplacementVersion,
            expectedReplacedVersion, reason, actor).SendAsync(service, canonical, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.LinkDecisions, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: record a typed relation between two decisions. How: kind is depends_on, supports or contradicts; supersedes " +
        "is not linkable here — supersede_decision creates it together with the status change — and " +
        "expectedProjectRevision must be the revision you last read. Effect: one edge both decisions resolve through; an " +
        "identical live edge replays.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionEdge>>> Link(
        [Description(ProjectIdText)] string projectId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("The decision the edge starts at.")]
        string sourceId,
        [Description("The decision the edge points to.")]
        string targetId,
        [Description("depends_on, supports or contradicts; supersedes is refused here.")]
        DecisionEdgeKind kind,
        [Description("Why the decisions are linked.")]
        string reason,
        [Description("The project revision you last read.")]
        long expectedProjectRevision,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.LinkDecisions, cancellationToken);
        var result = await new LinkRequest(taskId, sessionId, requestId, sourceId, targetId, kind, reason, expectedProjectRevision, actor)
            .SendAsync(service, canonical, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.UnlinkDecisions, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description("Why: remove a dependency, support or contradiction edge. How: supersession edges are permanent and refused. Effect: the edge leaves the graph but stays in history.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionEdge>>> Unlink(
        [Description(ProjectIdText)] string projectId,
        [Description("The edge to remove.")] string edgeId,
        [Description(TaskIdText)] string taskId,
        [Description(SessionIdText)] string sessionId,
        [Description(RequestIdText)] string requestId,
        [Description("Why the edge is removed.")]
        string reason,
        [Description("The project revision you last read.")]
        long expectedProjectRevision,
        [Description(ActorText)] string? actor = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Write, ToolNames.UnlinkDecisions, cancellationToken);
        var result = await new UnlinkRequest(taskId, sessionId, requestId, reason, expectedProjectRevision, actor)
            .SendAsync(service, canonical, edgeId, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.GetDecision, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: read one decision, its history or its graph neighbourhood. How: version reads a past revision; includeHistory and " +
        "includeGraph add the rest. Effect: the decision at that version plus the requested history or graph.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionReading>>> Get(
        [Description(ProjectIdText)] string projectId,
        [Description("The decision to read.")] string decisionId,
        [Description("A specific version; the current one when omitted.")]
        int? version = null,
        [Description("Include every version.")]
        bool includeHistory = false,
        [Description("Also walk the edges around the decision and return them under graph.")]
        bool includeGraph = false,
        [Description("With includeGraph: upstream, downstream or both.")]
        DecisionDirection direction = DecisionDirection.Upstream,
        [Description("With includeGraph: how many hops, 0-10.")]
        int depth = 2,
        [Description("With includeGraph: most nodes returned, 1-500.")]
        int maxNodes = 100,
        [Description("With includeGraph: also follow supports and contradicts edges.")]
        bool includeContext = false,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Read, ToolNames.GetDecision, cancellationToken);
        if (!includeGraph)
        {
            var details = await service.GetAsync(canonical, decisionId, version, includeHistory, cancellationToken);
            return await gate.WrapAsync(canonical,
                new DecisionResult<DecisionReading>(details.ProjectId, details.ProjectRevision, DecisionReading.From(details.Value)), cancellationToken);
        }

        var read = await service.GetWithGraphAsync(canonical, decisionId, version, includeHistory,
            new DecisionGraphRequest(decisionId, direction, depth, maxNodes, includeContext), cancellationToken);
        var reading = DecisionReading.From(read.Value.Details) with { Graph = read.Value.Graph };
        return await gate.WrapAsync(canonical, new DecisionResult<DecisionReading>(read.ProjectId, read.ProjectRevision, reading), cancellationToken);
    }

    [McpServerTool(Name = ToolNames.QueryDecisions, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description("Why: page through current decisions by text, category, status or task. How: query is literal text, not a search; afterId pages forward. Effect: a page ordered by id.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionQueryResult>>> Query(
        [Description(ProjectIdText)] string projectId,
        [Description("Literal search text (1-2000 chars); omit to list by id.")]
        string? query = null,
        [Description("Only this category.")] string? category = null,
        [Description("Only these statuses; all when omitted.")]
        IReadOnlyList<DecisionStatus>? statuses = null,
        [Description("Tasks to search: one of last (newest N tasks), all, or taskIds. The whole project when omitted.")]
        DecisionTaskSelector? selector = null,
        [Description("Page size, 1-100.")] int limit = 20,
        [Description("Return decisions after this id (from nextAfterId).")]
        string? afterId = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Read, ToolNames.QueryDecisions, cancellationToken);
        var result = await service.QueryAsync(canonical, new DecisionQuery(query, category, statuses, selector, limit, afterId), cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.FindDecisionPrecedents, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description("Why: find accepted decisions that may govern a situation. How: ranking is text match only, so judge each candidate yourself. Effect: a short candidate list, strongest first.")]
    public async Task<ApiEnvelope<DecisionResult<DecisionQueryResult>>> Precedents(
        [Description(ProjectIdText)] string projectId,
        [Description("The situation to match (1-2000 chars).")]
        string scenario,
        [Description("Only this category.")] string? category = null,
        [Description("How many, 1-20.")] int limit = 5,
        [Description("Include proposed, rejected, superseded, deprecated and expired decisions.")]
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(DecisionRequests.Explicit(projectId), AccessRequirement.Read, ToolNames.FindDecisionPrecedents, cancellationToken);
        var result = await new PrecedentsRequest(scenario, category, limit, includeInactive).SendAsync(service, canonical, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }
}
