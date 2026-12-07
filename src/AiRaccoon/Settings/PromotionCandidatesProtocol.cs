namespace AiRaccoon.Settings;

/// <summary>The wire contract of `share candidates list|reject`, shared by the endpoint and the CLI client.</summary>
internal static class PromotionCandidatesProtocol
{
    public const string Path = "/promotion-queue/candidates";

    public const string RejectPath = "/promotion-queue/candidates/reject";

    /// <summary>The problem-details member that names the refusal kind.</summary>
    public const string KindField = "kind";

    /// <summary>The list query string for the given options.</summary>
    public static string ListQuery(string? projectId, int limit, bool includeFullValue, bool allProjects)
    {
        var query = $"{Path}?limit={limit}&includeFullValue={Flag(includeFullValue)}&allProjects={Flag(allProjects)}";
        return projectId is null ? query : $"{query}&projectId={Uri.EscapeDataString(projectId)}";
    }

    private static string Flag(bool value) => value ? "true" : "false";
}

/// <summary>The body of a reject request: the project, and the hash to drop or null for the whole queue.</summary>
internal sealed record PromotionRejectRequest(string ProjectId, string? Hash);
