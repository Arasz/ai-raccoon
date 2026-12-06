using System.ComponentModel;

namespace AiRaccoon.Core.Setup;

/// <summary>A <see cref="DescriptionAttribute" /> whose text may hold <c>{command}</c>, replaced by <see cref="ToolName.Command" />.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Parameter)]
public sealed class CommandDescriptionAttribute(string template) : DescriptionAttribute(ToolName.Describe(template));
