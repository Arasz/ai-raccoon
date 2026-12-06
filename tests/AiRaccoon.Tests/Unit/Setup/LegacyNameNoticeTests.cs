using AiRaccoon.Setup;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LegacyNameNoticeTests
{
    [Fact]
    public async Task LegacyCommand_RunWritesExactlyOneNoticeLineFirstOnStderr_AndNothingToStdout()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new AppRunner(
            static (_, _, _) => throw new InvalidOperationException("no backend expected"),
            processPath: null,
            new StandardStreams(TextReader.Null, output, error),
            "ai-raccoon");

        var exit = await runner.Run(["--version"]);

        exit.ShouldBe(0);
        var lines = error.ToString().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        lines[0].ShouldContain("dotnet tool install -g racmem");
        lines[0].ShouldContain(".mcp.json");
        lines.Count(line => line.Contains("has moved to racmem", StringComparison.Ordinal)).ShouldBe(1);
        output.ToString().ShouldBeEmpty("stdout carries MCP JSON-RPC and must stay byte-clean");
    }

    [Fact]
    public async Task CurrentCommand_RunWritesNothingToStderr()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new AppRunner(
            static (_, _, _) => throw new InvalidOperationException("no backend expected"),
            processPath: null,
            new StandardStreams(TextReader.Null, output, error),
            "racmem");

        await runner.Run(["--version"]);

        error.ToString().ShouldNotContain("has moved");
        output.ToString().ShouldBeEmpty();
    }

    [Fact]
    public void For_LegacyName_IsASingleLineNamingTheMove()
    {
        var notice = LegacyNameNotice.For("ai-raccoon");

        notice.ShouldNotBeNull();
        notice.ShouldNotContain('\n');
        LegacyNameNotice.For("racmem").ShouldBeNull();
    }
}
