using System.Reflection;

namespace AiRaccoon.Core.Setup;

/// <summary>The command users type to run this tool, stamped into the assembly by the build from <c>$(ToolCommandName)</c>.</summary>
public static class ToolName
{
    private const string MetadataKey = "ToolCommandName";
    private const string Token = "{command}";

    /// <summary>The command name of this build, for example <c>racmem</c>.</summary>
    public static string Command { get; } = typeof(ToolName).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == MetadataKey)?.Value
        ?? throw new InvalidOperationException($"The assembly carries no {MetadataKey} metadata.");

    /// <summary>Returns <paramref name="template" /> with every <c>{command}</c> replaced by <see cref="Command" />.</summary>
    public static string Describe(string template) => template.Replace(Token, Command, StringComparison.Ordinal);
}
