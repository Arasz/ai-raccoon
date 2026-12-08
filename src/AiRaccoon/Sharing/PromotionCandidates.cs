using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Tools;

namespace AiRaccoon.Sharing;

/// <summary>The server side of <see cref="IPromotionCandidates" />: the tool gate, then the promotion queue.</summary>
public sealed class PromotionCandidates(IPromotionQueue queue, IToolGate gate) : IPromotionCandidates
{
    /// <summary>The gate operation names; these operations have no MCP tool.</summary>
    private const string ListOperation = "share-candidates-list";

    private const string RejectOperation = "share-candidates-reject";

    public async Task<PromotionCandidateList> ListAsync(string? projectId, int limit, bool includeFullValue, bool allProjects,
        CancellationToken cancellationToken = default)
    {
        if (projectId is not null && allProjects)
        {
            throw new ArgumentException("--project-id and --all-projects cannot be used together");
        }

        if (limit < 1)
        {
            throw new ArgumentException("limit must be at least 1");
        }

        var canonical = projectId;
        if (projectId is not null)
        {
            canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ListOperation, cancellationToken);
        }
        else if (!allProjects)
        {
            throw new ArgumentException("a project id is required unless every project's queue is asked for");
        }
        else
        {
            // No project to check, but the migration lock holds for every bank operation (ADR-0076).
            await gate.RequireBankAvailableAsync(ListOperation, cancellationToken);
        }

        var rows = await queue.ListAsync(canonical, limit, cancellationToken);
        return new PromotionCandidateList([.. rows.Select(row => ToCandidate(row, includeFullValue))]);
    }

    public async Task<PromotionRejectResult> RejectAsync(string projectId, string? hash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, RejectOperation, cancellationToken);
        return new PromotionRejectResult(await queue.DiscardAsync(canonical, hash, cancellationToken));
    }

    private static PromotionCandidate ToCandidate(PromotionQueueRow row, bool includeFullValue) =>
        new(row.ProjectId, row.Hash, row.Path, includeFullValue ? row.Value : Preview(row.Value),
            row.SourceFile, row.Score, row.Reasons, row.CreatedAt, row.UpdatedAt);

    private static string Preview(string value) =>
        value.Length <= SharedExtractionService.PreviewLength
            ? value
            : $"{value[..(SharedExtractionService.PreviewLength - 1)]}…";
}
