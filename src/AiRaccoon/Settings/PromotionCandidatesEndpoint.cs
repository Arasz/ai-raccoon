using AiRaccoon.Hosting.Node;
using AiRaccoon.Sharing;
using AiRaccoon.Tools;
using Microsoft.AspNetCore.Mvc;
using ModelContextProtocol;

namespace AiRaccoon.Settings;

/// <summary>
///     Serves `share candidates list|reject` (ADR-0075): the CLI reaches the propose tier through
///     <see cref="IPromotionCandidates" /> and never opens the bank. A refusal answers 422 problem
///     details with the reason; guarded by <see cref="McpTokenGate" />.
/// </summary>
internal static class PromotionCandidatesEndpoint
{
    extension(WebApplication webApplication)
    {
        internal void MapPromotionCandidates()
        {
            webApplication.MapGet(PromotionCandidatesProtocol.Path,
                ([FromQuery] string? projectId, [FromQuery] int limit, [FromQuery] bool includeFullValue, [FromQuery] bool allProjects,
                        IPromotionCandidates candidates, CancellationToken ctx) =>
                    RefusingAsync(async () =>
                        Results.Ok(await candidates.ListAsync(projectId, limit, includeFullValue, allProjects, ctx))));

            webApplication.MapPost(PromotionCandidatesProtocol.RejectPath,
                (PromotionRejectRequest request, IPromotionCandidates candidates, CancellationToken ctx) =>
                    RefusingAsync(async () => Results.Ok(await candidates.RejectAsync(request.ProjectId, request.Hash, ctx))));
        }
    }

    /// <summary>The refusal kind the CLI maps to an exit code: the tool refusal prefix, or the prefix an McpException message carries.</summary>
    private static string KindOf(Exception ex) =>
        ToolRefusals.PrefixFor(ex)
        ?? (ex is McpException && ex.Message.IndexOf(':') is > 0 and var colon ? ex.Message[..colon] : "invalid-argument");

    private static async Task<IResult> RefusingAsync(Func<Task<IResult>> handle)
    {
        try
        {
            return await handle();
        }
        catch (Exception ex) when (ex is ArgumentException or McpException || ToolRefusals.PrefixFor(ex) is not null)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity, title: "Sharing candidates refused",
                extensions: new Dictionary<string, object?> { [PromotionCandidatesProtocol.KindField] = KindOf(ex) });
        }
    }
}
