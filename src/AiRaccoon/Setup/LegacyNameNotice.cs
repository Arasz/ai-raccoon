namespace AiRaccoon.Setup;

/// <summary>The one-line stderr notice the final <c>ai-raccoon</c> package prints to say the tool moved to <c>racmem</c>.</summary>
public static class LegacyNameNotice
{
    private const string LegacyCommand = "ai-raccoon";

    private const string Notice =
        $"{LegacyCommand} has moved to racmem: run 'dotnet tool install -g racmem', change \"command\" to \"racmem\" in your .mcp.json, then run 'dotnet tool uninstall -g {LegacyCommand}'.";

    /// <summary>The notice for <paramref name="command" />, or null when it is not the legacy command name.</summary>
    public static string? For(string command) => command == LegacyCommand ? Notice : null;
}
