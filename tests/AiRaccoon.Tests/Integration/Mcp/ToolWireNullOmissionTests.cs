using AiRaccoon.Tests.E2E;
using ModelContextProtocol.Protocol;
using Shouldly;
using xRetry.v3;
using Xunit;

namespace AiRaccoon.Tests.Integration.Mcp;

/// <summary>Tool results without an output schema omit null members on the wire (ADR-0088).</summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class ToolWireNullOmissionTests
{
    [RetryFact]
    public async Task ToolResults_FromTheRealServer_CarryNoNullMembers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        IReadOnlyList<string> projects = ["acme"];
        await using var factory = new McpServerFactory { Projects = projects };
        await using var client = await factory.CreateClientAsync();

        // Each of these envelopes has members that are null on an empty bank.
        (await TextOf("get_statistics", new Dictionary<string, object?> { ["projectId"] = "acme" })).ShouldNotContain(":null");
        (await TextOf("initialize_workspace", new Dictionary<string, object?> { ["projectId"] = "acme" })).ShouldNotContain(":null");
        (await TextOf("query", new Dictionary<string, object?> { ["projectId"] = "acme", ["query"] = "quick fox", ["sessionId"] = "wire-test" })).ShouldNotContain(":null");
        return;

        async Task<string> TextOf(string tool, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken);
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            result.IsError.ShouldNotBe(true, text);
            return text;
        }
    }
}
