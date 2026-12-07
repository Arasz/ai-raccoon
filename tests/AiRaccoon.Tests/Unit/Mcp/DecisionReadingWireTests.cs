using System.Text.Json;
using AiRaccoon.Tools;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class DecisionReadingWireTests
{
    [Fact]
    public void ReadWithoutGraph_SerializesGraphAsNull()
    {
        var reading = new DecisionReading(null!, [], 0);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(reading, DecisionTools.SerializerOptions));

        json.RootElement.TryGetProperty("graph", out var graph).ShouldBeTrue();
        graph.ValueKind.ShouldBe(JsonValueKind.Null);
    }
}
