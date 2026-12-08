namespace AiRaccoon.Tools;

/// <summary>Parameter texts shared by several memory tools, so each fact is written once.</summary>
internal static class ToolText
{
    /// <summary>The <c>projectId</c> text for tools that fall back to the working directory's project.</summary>
    public const string ProjectId =
        "Registered project id. Optional: when omitted, the server resolves the project from the working directory and refuses the call when none matches.";
}
