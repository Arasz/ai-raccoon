using System.Text.Json;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.Projects;
using AiRaccoon.Observability;
using AiRaccoon.Tests.Unit.Projects;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using ModelContextProtocol.Protocol;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Observability;

/// <summary>The bank uses the current alias map; the counter keeps the caller's spelling.</summary>
[Collection(ProjectIdAliasDefaultCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ToolTelemetryBankFoldTests : IDisposable
{
    private const string Loser = "bank-fold-old-slug";
    private const string Winner = "bank-fold-new-slug";

    public ToolTelemetryBankFoldTests()
    {
        ProjectIdAliasMap.ReplaceDefault(new ProjectIdAliasMap(
            [new ProjectIdAliasEntry(Loser, Winner)], [Winner], []));
    }

    public void Dispose()
    {
        ProjectIdAliasMap.ResetDefault();
    }

    [Fact]
    public async Task NoMigrationGate_FoldsBankMeasurementToWinner()
    {
        var recorder = new RecordingRecorder();
        await ToolTelemetry.RecordAsync(new ToolCallMetrics(SharedTraceContext.Current), "query", Arguments(Loser),
            _ => ValueTask.FromResult(new CallToolResult()), CancellationToken.None, recorder);
        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe(Winner);
    }

    [Fact]
    public async Task AliasMapChange_IsObservedOnTheNextCall_CounterKeepsRaw()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var collector = new MetricCollector<long>(metrics.Meter, OtlpNames.ToolInvocations);
        var recorder = new RecordingRecorder();
        await ToolTelemetry.RecordAsync(metrics, "query", Arguments(Loser),
            _ => ValueTask.FromResult(new CallToolResult()), CancellationToken.None, recorder);
        ProjectIdAliasMap.ReplaceDefault(new ProjectIdAliasMap(
            [new ProjectIdAliasEntry(Loser, "another-winner")], ["another-winner"], []));
        await ToolTelemetry.RecordAsync(metrics, "query", Arguments(Loser),
            _ => ValueTask.FromResult(new CallToolResult()), CancellationToken.None, recorder);

        recorder.Recorded.Select(row => row.ProjectId).ShouldBe([Winner, "another-winner"]);
        var counters = collector.GetMeasurementSnapshot();
        counters.Count.ShouldBe(2);
        counters.ShouldAllBe(row => (string?)row.Tags["project_id"] == Loser);
    }

    [Fact]
    public async Task MultiProjectCall_FoldsEachMemberForTheBank()
    {
        var recorder = new RecordingRecorder();
        const string xGuid = "{0x0199a1b2,0x0000,0x7000,{0x80,0x00,0x00,0x00,0x00,0x00,0x00,0xc1}}";
        var arguments = new Dictionary<string, JsonElement>
        {
            ["action"] = JsonSerializer.SerializeToElement("memory_sharing"),
["projectIds"] = JsonSerializer.SerializeToElement(new object?[] { xGuid, Loser, "unmapped,raw,id", 42 })
        };

        await ToolTelemetry.RecordAsync(new ToolCallMetrics(SharedTraceContext.Current), "trigger_maintenance",
            arguments, _ => ValueTask.FromResult(new CallToolResult()), CancellationToken.None, recorder);

        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe($"0199a1b2-0000-7000-8000-0000000000c1,{Winner},unmapped,raw,id");
    }

    [Theory]
    [InlineData("{0x0199a1b2,0x0000,0x7000,{0x80,0x00,0x00,0x00,0x00,0x00,0x00,0xc1}}", "0199a1b2-0000-7000-8000-0000000000c1")]
    [InlineData("unmapped-raw-id", "unmapped-raw-id")]
    [InlineData("unmapped,raw,id", "unmapped,raw,id")]
    public async Task BankMeasurement_CanonicalizesGuidAndPreservesUnknownRawText(string input, string expected)
    {
        var recorder = new RecordingRecorder();
        await ToolTelemetry.RecordAsync(new ToolCallMetrics(SharedTraceContext.Current), "query", Arguments(input),
            _ => ValueTask.FromResult(new CallToolResult()), CancellationToken.None, recorder);
        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe(expected);
    }

    private static Dictionary<string, JsonElement> Arguments(string projectId) =>
        new() { ["projectId"] = JsonSerializer.SerializeToElement(projectId) };

    private sealed class RecordingRecorder : IMeasurementRecorder
    {
        public List<Measurement> Recorded { get; } = [];

        public void Record(Measurement measurement) => Recorded.Add(measurement);
    }
}
