using System.Reflection;
using AiRaccoon.Core.Setup;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ToolNameTests
{
    [Fact]
    public void Command_IsTheBuildTimeToolCommandName()
    {
        var stamped = typeof(ToolName).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "ToolCommandName")
            .Value;

        stamped.ShouldNotBeNullOrWhiteSpace();
        ToolName.Command.ShouldBe(stamped);
    }

    [Fact]
    public void Command_IsTheSameValueInTheServerAssembly()
    {
        var stamped = typeof(AiRaccoon.Observability.ServerInfo).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "ToolCommandName")
            .Value;

        stamped.ShouldBe(ToolName.Command);
    }

    [Fact]
    public void Describe_ReplacesTheCommandToken()
    {
        ToolName.Describe("run '{command} serve'").ShouldBe($"run '{ToolName.Command} serve'");
    }
}
