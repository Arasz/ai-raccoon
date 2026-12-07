using JetBrains.Annotations;

namespace AiRaccoon.Sharing;

/// <summary>The operator's view of the propose tier: list the ranked sharing candidates, or reject them.</summary>
public interface IPromotionCandidates
{
    /// <summary>Lists queued candidates by score; <paramref name="projectId" /> null lists every project and needs <paramref name="allProjects" />.</summary>
    Task<PromotionCandidateList> ListAsync(string? projectId, int limit, bool includeFullValue, bool allProjects,
        CancellationToken cancellationToken = default);

    /// <summary>Drops one queued candidate without promoting it, or the project's whole queue when <paramref name="hash" /> is null.</summary>
    Task<PromotionRejectResult> RejectAsync(string projectId, string? hash, CancellationToken cancellationToken = default);
}

/// <summary>Queued candidates, highest score first.</summary>
public sealed record PromotionCandidateList(IReadOnlyList<PromotionCandidate> Rows);

/// <summary>A queued candidate for review; Value is a preview unless the full value was asked for.</summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record PromotionCandidate(
    string ProjectId,
    string Hash,
    string Path,
    string Value,
    string? SourceFile,
    double Score,
    IReadOnlyList<string> Reasons,
    long CreatedAt,
    long UpdatedAt);

/// <summary>How many queued candidates a reject removed; 0 for an unknown hash.</summary>
public sealed record PromotionRejectResult(int Rejected);

/// <summary>The CLI graph that never binds the server store: candidates live behind the server only.</summary>
internal sealed class DirectGraphPromotionCandidates : IPromotionCandidates
{
    public Task<PromotionCandidateList> ListAsync(string? projectId, int limit, bool includeFullValue, bool allProjects,
        CancellationToken cancellationToken = default) =>
        throw Refused();

    public Task<PromotionRejectResult> RejectAsync(string projectId, string? hash, CancellationToken cancellationToken = default) => throw Refused();

    private static NotSupportedException Refused() => new("ai-raccoon: sharing candidates are read and rejected only through the server; this command writes the bank directly");
}

/// <summary>The server refused a sharing-candidates request; <see cref="Kind" /> is the refusal kind it reported.</summary>
internal sealed class SharingRefusedException(string kind, string message) : Exception(message)
{
    public string Kind { get; } = kind;
}
