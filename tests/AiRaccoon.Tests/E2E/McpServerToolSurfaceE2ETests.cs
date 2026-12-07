using System.Text.Json;
using System.Text.Json.Nodes;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sqlite.Encryption;
using AiRaccoon.Infrastructure.Sqlite.Encryption.Providers;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Xunit;
using xRetry.v3;
using SqliteMemoryStore = AiRaccoon.Infrastructure.Sqlite.Memory.SqliteMemoryStore;

namespace AiRaccoon.Tests.E2E;

/// <summary>
///     Tool-surface parity over the real HTTP MCP server: tools/list must surface exactly the tools
///     the product declares, derived at test time rather than pinned,
///     and every tool not already round-tripped by <see cref="McpServerE2ETests"/> answers a
///     minimal call over the wire.
/// </summary>
[Trait(TestCategories.Category, TestCategories.E2E)]
[Trait(TestCategories.Speed, TestCategories.Nightly)]
[Collection(E2ETestCollection.Name)]
public class McpServerToolSurfaceE2ETests : IAsyncLifetime
{
    private const string ProjectId = "surface-test";

    private static readonly IReadOnlyDictionary<string, ToolHints> ExpectedHints = new Dictionary<string, ToolHints>
    {
        ["add_memory"] = new ToolHints(false, false, false, true),
        ["add_watch"] = new ToolHints(false, true, true, true),
        ["amend_decision"] = new ToolHints(false, false, true, false),
        ["close_workspace"] = new ToolHints(false, true, true, true),
        ["delete_context"] = new ToolHints(false, true, true, false),
        ["delete_entry"] = new ToolHints(false, true, true, false),
        ["delete_memory_from_ranking"] = new ToolHints(false, true, true, false),
        ["discard_workspace"] = new ToolHints(false, true, true, false),
        ["embed_deferred_entries"] = new ToolHints(false, false, false, true),
        ["export_decisions"] = new ToolHints(true, false, true, false),
        ["find_decision_precedents"] = new ToolHints(true, false, true, false),
        ["get_decision"] = new ToolHints(true, false, true, false),
        ["get_decision_graph"] = new ToolHints(true, false, true, false),
        ["get_engine_statistics"] = new ToolHints(true, false, true, false),
        ["get_entry"] = new ToolHints(true, false, true, false),
        ["get_index"] = new ToolHints(true, false, true, false),
        ["get_memories_sharing_ranking"] = new ToolHints(true, false, true, false),
        ["get_project_id"] = new ToolHints(true, false, true, false),
        ["get_quality_report"] = new ToolHints(true, false, true, false),
        ["get_store_statistics"] = new ToolHints(true, false, true, false),
        ["get_watch_status"] = new ToolHints(true, false, true, false),
        ["get_workspace_status"] = new ToolHints(true, false, true, false),
        ["ingest_directory"] = new ToolHints(false, false, false, true),
        ["ingest_file"] = new ToolHints(false, false, false, true),
        ["initialize_workspace"] = new ToolHints(false, false, false, false),
        ["link_decisions"] = new ToolHints(false, false, true, false),
        ["preview_decisions"] = new ToolHints(true, false, true, false),
        ["query"] = new ToolHints(false, false, false, true),
        ["query_decisions"] = new ToolHints(true, false, true, false),
        ["record_decision"] = new ToolHints(false, false, true, false),
        ["register_decision_task"] = new ToolHints(false, false, true, false),
        ["remove_watch"] = new ToolHints(false, true, true, false),
        ["save_project_id_token"] = new ToolHints(false, false, false, false),
        ["set_memory_ttl"] = new ToolHints(false, true, true, false),
        ["set_memory_usage_record"] = new ToolHints(false, false, true, false),
        ["set_query_result_grade"] = new ToolHints(false, false, true, false),
        ["share_memory"] = new ToolHints(false, true, true, true),
        ["supersede_decision"] = new ToolHints(false, false, true, false),
        ["sync_to_cloud"] = new ToolHints(false, true, false, true),
        ["transition_decision"] = new ToolHints(false, false, true, false),
        ["trigger_memory_cleanup"] = new ToolHints(false, true, false, false),
        ["trigger_memory_sharing"] = new ToolHints(false, true, false, true),
        ["unlink_decisions"] = new ToolHints(false, false, true, false)
    };

    private McpClient _client = null!;
    private McpServerFactory _factory = null!;
    private FakeEmbeddingEndpoint _openAi = null!;

    public async ValueTask InitializeAsync()
    {
        await TestData.CreateBundledModel().EnsureAsync(TestContext.Current.CancellationToken);
        _openAi = await FakeEmbeddingEndpoint.StartAsync(TestContext.Current.CancellationToken);
        _factory = new McpServerFactory { Projects = [ProjectId] };
        _client = await _factory.CreateClientAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        await _factory.DisposeAsync();
        await _openAi.DisposeAsync();
    }

    [RetryFact]
    public async Task ToolsList_SurfacesEveryRegisteredTool()
    {
        var tools = await _client.ListToolsAsync((RequestOptions?)null, TestContext.Current.CancellationToken);
        var names = tools.Select(t => t.Name).ToArray();

        names.OrderBy(n => n, StringComparer.Ordinal).ShouldBe(RegisteredTools.Names());
    }

    [RetryFact]
    public async Task ToolsList_DeclaresBehaviorHintsForEveryTool()
    {
        var response = await _client.SendRequestAsync(
            new JsonRpcRequest { Method = RequestMethods.ToolsList }, TestContext.Current.CancellationToken);
        var tools = response.Result!["tools"]!.AsArray()
            .ToDictionary(tool => (string)tool!["name"]!, tool => tool!);
        var names = RegisteredTools.Names();

        tools.Keys.OrderBy(name => name, StringComparer.Ordinal).ShouldBe(names);
        ExpectedHints.Keys.OrderBy(name => name, StringComparer.Ordinal).ShouldBe(names);

        foreach (var (name, expected) in ExpectedHints)
        {
            var annotations = tools[name]["annotations"]?.AsObject();
            annotations.ShouldNotBeNull($"{name} omits annotations");

            foreach (var (hint, value) in expected.Values())
            {
                annotations!.ContainsKey(hint).ShouldBeTrue($"{name} omits {hint}");
                annotations[hint]!.GetValue<bool>().ShouldBe(value, $"{name}.{hint}");
            }
        }
    }

    [RetryFact]
    public async Task UncoveredTools_RoundTripOverTheWire()
    {
        var list = await CallAsync("get_index", ("projectId", ProjectId));
        Text(list).ShouldNotBeNullOrWhiteSpace();

        var write = await CallAsync("add_memory", ("projectId", ProjectId), ("content", "surface parity fact"));
        var hash = JsonDocument.Parse(Text(write)).RootElement.GetProperty("data").GetProperty("hash").GetString();
        hash.ShouldNotBeNullOrWhiteSpace();
        var delete = await CallAsync("delete_entry", ("projectId", ProjectId), ("hash", hash));
        JsonDocument.Parse(Text(delete)).RootElement.GetProperty("data").GetProperty("deleted").GetInt32().ShouldBe(1);

        await CallAsync("add_memory", ("projectId", ProjectId), ("content", "context purge me"));
        var deleteContext = await CallAsync("delete_context", ("projectId", ProjectId), ("context", $"project:{ProjectId}"));
        JsonDocument.Parse(Text(deleteContext)).RootElement.GetProperty("data").GetProperty("deleted").GetInt32().ShouldBe(1);

        var file = Path.Combine(Path.GetTempPath(), $"ai-raccoon-surface-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, "ingested surface fact", TestContext.Current.CancellationToken);
        try
        {
            var ingest = await CallAsync("ingest_file", ("projectId", ProjectId), ("path", file));
            JsonDocument.Parse(Text(ingest)).RootElement.GetProperty("data").GetProperty("indexed").GetInt32().ShouldBe(1);
        }
        finally
        {
            File.Delete(file);
        }

        var dir = Directory.CreateTempSubdirectory("ai-raccoon-surface-");
        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "note.md"), "directory surface fact", TestContext.Current.CancellationToken);
        try
        {
            var scanned = await CallAsync("ingest_directory", ("projectId", ProjectId), ("path", dir.FullName));
            JsonDocument.Parse(Text(scanned)).RootElement.GetProperty("data").GetProperty("scanned").GetInt32().ShouldBe(1);
        }
        finally
        {
            dir.Delete(true);
        }

        // trigger_memory_cleanup: dry-run (default) reports the {candidates, deleted} shape.
        var sweep = await CallAsync("trigger_memory_cleanup", ("projectId", ProjectId));
        using var sweepDoc = JsonDocument.Parse(Text(sweep));
        sweepDoc.RootElement.GetProperty("data").GetProperty("candidates").ValueKind.ShouldBe(JsonValueKind.Array);
        sweepDoc.RootElement.GetProperty("data").GetProperty("deleted").ValueKind.ShouldBe(JsonValueKind.Array);

        // trigger_memory_sharing: propose mode returns {candidates, promotedHashes} without sharing.
        var extract = await CallAsync("trigger_memory_sharing",
            ("projectIds", new[] { ProjectId }), ("mode", "propose"));
        using var extractDoc = JsonDocument.Parse(Text(extract));
        extractDoc.RootElement.GetProperty("data").GetProperty("candidates").ValueKind.ShouldBe(JsonValueKind.Array);
        extractDoc.RootElement.GetProperty("data").GetProperty("promotedHashes").ValueKind.ShouldBe(JsonValueKind.Array);

        // get_memories_sharing_ranking/discard: the propose tier on a fresh project is empty.
        var promotionList = await CallAsync("get_memories_sharing_ranking", ("projectId", ProjectId));
        using var promotionDoc = JsonDocument.Parse(Text(promotionList));
        promotionDoc.RootElement.GetProperty("data").GetProperty("rows").ValueKind.ShouldBe(JsonValueKind.Array);
        var promotionDiscard = await CallAsync("delete_memory_from_ranking", ("projectId", ProjectId));
        JsonDocument.Parse(Text(promotionDiscard)).RootElement.GetProperty("data").GetProperty("discarded").GetInt32()
            .ShouldBe(0);

        var watchDir = Directory.CreateTempSubdirectory("ai-raccoon-surface-watch-");
        try
        {
            await SeedWatchConfigAsync(watchDir.FullName);

            var add = await CallAsync("add_watch", ("projectId", ProjectId), ("path", watchDir.FullName));
            var addText = Text(add);
            addText.ShouldContain($"\"path\":\"{watchDir.FullName}\"");

            var status = await CallAsync("get_watch_status", ("projectId", ProjectId));
            using var statusDoc = JsonDocument.Parse(Text(status));
            var watches = statusDoc.RootElement.GetProperty("data").GetProperty("watches");
            var watch = watches.EnumerateArray()
                .First(w => w.GetProperty("path").GetString() == watchDir.FullName);
            var state = watch.GetProperty("state").GetString()?.ToLowerInvariant();
            state.ShouldBeOneOf("scanning", "healthy");

            var remove = await CallAsync("remove_watch", ("projectId", ProjectId), ("path", watchDir.FullName));
            Text(remove).ShouldContain($"\"path\":\"{watchDir.FullName}\"");
        }
        finally
        {
            try
            {
                watchDir.Delete(true);
            }
            catch (IOException)
            {
                // An in-flight background scan may still hold a file handle; best-effort cleanup.
            }
        }

        await CallAsync("delete_context", ("projectId", ProjectId), ("context", $"project:{ProjectId}"));
    }

    private async Task SeedWatchConfigAsync(string tempDir)
    {
        var options = new InfrastructureOptions { DataRoot = _factory.DataRoot, Scope = InstallScope.User };
        var factory = new SqliteConnectionFactory(options,
            new EncryptionKeyResolver(new EncryptionSourceSidecar(SqliteConnectionFactory.BankPathFor(options)),
                [new EnvEncryptionKeyProvider()]));
        var store = TestData.CreateMemoryStore(factory, NullLogger<SqliteMemoryStore>.Instance, new SqliteMemorySourceStore(factory), TestData.RealMarkdownChunker(), TimeProvider.System,
            TestData.CreateEmbeddingService(), null, null, null, null, null, null, null);
        await store.SetSettingAsync(WatchConfigKeys.EnabledProject(ProjectId), "true");
        await store.SetSettingAsync(IngestScopeKeys.ScopeProject(ProjectId), IngestScopeKeys.Serialize([tempDir]));
    }

    private async Task<CallToolResult> CallAsync(string tool, params (string Key, object? Value)[] arguments)
    {
        var dict = arguments.ToDictionary(a => a.Key, a => a.Value);
        return await _client.CallToolAsync(tool, dict, null, null, TestContext.Current.CancellationToken);
    }

    private static string Text(CallToolResult result)
    {
        // isError is absent (null) on success in the MCP protocol — only true on failures.
        result.IsError.ShouldNotBe(true);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }

    private sealed record ToolHints(bool ReadOnly, bool Destructive, bool Idempotent, bool OpenWorld)
    {
        public IEnumerable<(string Hint, bool Value)> Values() =>
        [
            ("readOnlyHint", ReadOnly),
            ("destructiveHint", Destructive),
            ("idempotentHint", Idempotent),
            ("openWorldHint", OpenWorld)
        ];
    }
}
