using System.CommandLine;
using System.Text.Json;
using AiRaccoon.Sharing;

namespace AiRaccoon.Setup.Cli.Commands;

/// <summary>`share candidates list|reject`: a thin client over <see cref="IPromotionCandidates" />, served by the running server.</summary>
public sealed class ShareCommands(IPromotionCandidates candidates)
{
    private static readonly JsonSerializerOptions Output = new(JsonSerializerOptions.Web) { WriteIndented = true };

    /// <summary>Prints the ranked candidates as JSON.</summary>
    public async Task<int> ListCandidatesAsync(ParseResult parseResult, StandardStreams streams, CancellationToken cancellationToken)
    {
        var list = await candidates.ListAsync(
            parseResult.GetValue<string?>("--project-id"),
            parseResult.GetValue<int>("--limit"),
            parseResult.GetValue<bool>("--full"),
            parseResult.GetValue<bool>("--all-projects"),
            cancellationToken);
        await streams.WriteOutputLineAsync(JsonSerializer.Serialize(list, Output));
        return 0;
    }

    /// <summary>Drops one candidate, or the project's whole queue when no hash is given, and prints the count.</summary>
    public async Task<int> RejectCandidatesAsync(ParseResult parseResult, StandardStreams streams, CancellationToken cancellationToken)
    {
        var projectId = parseResult.GetValue<string>("--project-id")!;
        var result = await candidates.RejectAsync(projectId, parseResult.GetValue<string?>("--hash"), cancellationToken);
        await streams.WriteOutputLineAsync($"{projectId}: rejected {result.Rejected} candidate(s)");
        return 0;
    }
}
