using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.SearchQuality;
using ModelContextProtocol.Server;

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tools over ISearchQualityService — no business logic here.</summary>
public sealed class QualityTools(
    ISearchQualityService qualityService,
    IToolGate gate)
{
    [McpServerTool(Name = ToolNames.RecordUsage, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description(
        "Records how the result of a prior query call was used, by its correlationId: the items the agent used, a usefulness grade, or both. " +
        "Recording an item twice keeps one entry. get_entry with a correlationId records its entry already. A blank item or a rank below 1 refuses the whole call before anything is recorded. " +
        "Returns {recorded}: false when no query record with that correlationId belongs to this project. " +
        "A call with neither used nor grade is refused with invalid-argument. get_statistics section=quality reads the aggregate.")]
    public async Task<ApiEnvelope<UsageResult>> RecordUsage(
        [Description(ToolText.ProjectId)] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The correlationId from the meta of the query call this usage is about.")]
        string correlationId,
        [Description("The returned items the agent used: each a content hash or an absolute file path, with its 1-based rank when known.")]
        IReadOnlyList<UsedItem>? used = null,
        [Description("Usefulness grade of the whole result, from 1 (useless) to 5 (best).")] [Range(1, 5)]
        int? grade = null,
        [Description("With grade only: a short note explaining the grade.")]
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.RecordUsage, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        if (used is not { Count: > 0 } && grade is null)
        {
            throw new ArgumentException("record_usage needs used, grade, or both.");
        }

        switch (grade)
        {
            case < 1 or > 5:
                throw new ArgumentException($"grade must be between 1 and 5 (was {grade}).");
            case null when note is not null:
                throw new ArgumentException("note goes with grade.");
        }

        foreach (var item in used ?? [])
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Item, nameof(used));
            if (item.Rank is < 1)
            {
                throw new ArgumentException($"rank must be 1 or more (was {item.Rank}).", nameof(used));
            }
        }

        var recorded = true;
        foreach (var item in used ?? [])
        {
            recorded &= await qualityService.RecordFollowThroughAsync(canonical, correlationId, item.Item, item.Rank, cancellationToken);
        }

        if (grade is { } value)
        {
            recorded &= await qualityService.RecordGradeAsync(canonical, correlationId, value, note, cancellationToken);
        }

        return await gate.WrapAsync(canonical, new UsageResult(recorded), cancellationToken);
    }

    /// <summary>One returned item the agent used.</summary>
    public sealed record UsedItem(
        [property: Description("A content hash or an absolute file path from the query result.")]
        string Item,
        [property: Description("The 1-based rank the item was served at, when known.")]
        int? Rank = null);

    public sealed record UsageResult(
        [property: Description("True when a query record with this correlationId belongs to this project and was updated.")]
        bool Recorded);
}
