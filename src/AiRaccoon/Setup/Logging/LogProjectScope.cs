namespace AiRaccoon.Setup.Logging;

/// <summary>Logger scope state naming the projects of the lines logged inside it.</summary>
internal sealed record LogProjectScope(IReadOnlyList<string> ProjectIds);
