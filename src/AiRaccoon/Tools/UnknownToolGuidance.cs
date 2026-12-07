namespace AiRaccoon.Tools;

/// <summary>
///     What the server says to a caller that named a tool it does not have. A renamed name gets
///     the name to call instead — the 2.0.0 rename shipped with no aliases, so a client still
///     speaking the old names can only be helped by being told; any other name gets the general
///     unknown-tool message. The tool surface itself is the source of truth for what exists
///     (<see cref="McpToolInventory" />, generated from the <c>[McpServerTool]</c> declarations).
/// </summary>
internal static class UnknownToolGuidance
{
    private static readonly HashSet<string> KnownTools = new(McpToolInventory.Names(), StringComparer.Ordinal);

    /// <summary>Whether this server has a tool with that name.</summary>
    internal static bool IsKnownTool(string? name) => name is not null && KnownTools.Contains(name);

    /// <summary>
    ///     The wire text for a call that named a tool this server does not have: the current name
    ///     of a renamed tool, or the general message.
    /// </summary>
    internal static string Message(string name) => $"{ToolRefusals.UnknownToolPrefix}: {Reason(name)}{Remedy(name)}";

    /// <summary>What the log record says — the same fact, without repeating the wire text.</summary>
    internal static string Reason(string name)
    {
        if (RemovedToolNames.Map.ContainsKey(name))
        {
            return $"'{name}' was removed in {RemovedToolNames.RemovedInVersion}";
        }

        if (RenamedToolNames.Map.TryGetValue(name, out var renamed))
        {
            return RemovedToolNames.Map.ContainsKey(renamed)
                ? $"'{name}' was renamed to '{renamed}' in {RenamedToolNames.RenamedInVersion}, and '{renamed}' was removed in {RemovedToolNames.RemovedInVersion}"
                : $"'{name}' was renamed to '{renamed}' in {RenamedToolNames.RenamedInVersion}";
        }

        return $"'{name}' is not a tool on this server";
    }

    private static string Remedy(string name)
    {
        var current = RenamedToolNames.Map.GetValueOrDefault(name, name);
        if (RemovedToolNames.Map.TryGetValue(current, out var replacement))
        {
            return $" — {replacement.Instead}.";
        }

        return current != name
            ? $" — call '{current}' instead."
            : $". This server exposes {McpToolInventory.Names().Count} tools; call tools/list to see them.";
    }
}
