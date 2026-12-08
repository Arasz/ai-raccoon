using System.Text.RegularExpressions;
using AiRaccoon.Tools;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     The guidance a caller gets for a tool name this server does not have: the name to call
///     instead when the name was renamed in 2.0.0, and the general unknown-tool message otherwise.
///     The rename map is a hand-written list of facts about a past release, so it is guarded from
///     both directions — a name that came back onto the surface (an alias crept in) and a target
///     that left it (a later rename) both fail here, and the map is compared with the changelog
///     table that records the same rename.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class UnknownToolGuidanceTests
{
    [Fact]
    public void Message_ForARenamedName_NamesTheToolToCall()
    {
        var message = UnknownToolGuidance.Message("memory_search");

        message.ShouldStartWith($"{ToolRefusals.UnknownToolPrefix}:");
        message.ShouldContain("'query'");
    }

    [Fact]
    public void Message_ForAnUnknownName_SaysThereIsNoSuchTool()
    {
        var message = UnknownToolGuidance.Message("no_such_tool");

        message.ShouldStartWith($"{ToolRefusals.UnknownToolPrefix}:");
        message.ShouldContain("no_such_tool");
        message.ShouldContain("tools/list");
    }

    /// <summary>The renamed names are gone from the surface — 2.0.0 shipped no aliases.</summary>
    [Fact]
    public void RenamedNames_AreNotOnTheCurrentSurface()
    {
        var surface = McpToolInventory.Names().ToHashSet(StringComparer.Ordinal);

        var stillThere = RenamedToolNames.Map.Keys.Where(surface.Contains).Order(StringComparer.Ordinal).ToList();

        stillThere.ShouldBeEmpty(
            $"these renamed tools are back on the surface: {string.Join(", ", stillThere)}");
    }

    /// <summary>
    ///     Every name the 2.0.0 map points at is a tool this server has, or a name 5.0.0 replaced —
    ///     a target that left the surface with no replacement would send the caller nowhere.
    /// </summary>
    [Fact]
    public void RenameTargets_AreOnTheCurrentSurfaceOrReplaced()
    {
        var surface = McpToolInventory.Names().ToHashSet(StringComparer.Ordinal);

        var missing = RenamedToolNames.Map.Values.Distinct(StringComparer.Ordinal)
            .Where(name => !surface.Contains(name) && !RemovedToolNames.Map.ContainsKey(name))
            .Order(StringComparer.Ordinal).ToList();

        missing.ShouldBeEmpty(
            $"the rename map points at tools this server does not have: {string.Join(", ", missing)}");
    }

    public static TheoryData<string, string> RemovedNames() => new()
    {
        { "close_workspace", "" },
        { "discard_workspace", "'close_workspace'" },
        { "delete_entry", "'delete_memory'" },
        { "delete_context", "'delete_memory'" },
        { "ingest_file", "'ingest'" },
        { "ingest_directory", "'ingest'" },
        { "get_store_statistics", "'get_statistics'" },
        { "get_engine_statistics", "'get_statistics'" },
        { "get_quality_report", "'get_statistics'" },
        { "set_memory_usage_record", "'record_usage'" },
        { "set_query_result_grade", "'record_usage'" },
        { "get_decision_graph", "'get_decision'" },
        { "export_decisions", "decisions export" },
        { "preview_decisions", "decisions preview" },
        { "get_memories_sharing_ranking", "share candidates list" },
        { "delete_memory_from_ranking", "share candidates reject" },
        { "embed_deferred_entries", "background" },
        { "set_memory_ttl", "'update_memory'" },
        { "trigger_memory_cleanup", "'trigger_maintenance' with action=memory_cleanup" },
        { "trigger_memory_sharing", "'trigger_maintenance' with action=memory_sharing" },
        { "sync_to_cloud", "'trigger_maintenance' with action=cloud_sync" }
    };

    /// <summary>Each name 5.0.0 removed answers with what to do instead: the tool to call, or the command to run.</summary>
    [Theory]
    [MemberData(nameof(RemovedNames))]
    public void Message_ForANameRemovedIn500_SaysWhatToDoInstead(string name, string instead)
    {
        if (instead.Length == 0)
        {
            RemovedToolNames.Map.ShouldNotContainKey(name);
            return;
        }

        var message = UnknownToolGuidance.Message(name);

        message.ShouldStartWith($"{ToolRefusals.UnknownToolPrefix}:");
        message.ShouldContain("5.0.0");
        message.ShouldContain(instead);
    }

    [Fact]
    public void Message_ForANameRenamedIn200AndReplacedIn500_NamesTheCurrentTool()
    {
        var message = UnknownToolGuidance.Message("memory_stats");

        message.ShouldContain("'get_statistics'");
        message.ShouldContain("section");
    }

    [Fact]
    public void RemovedNames_AreNotOnTheCurrentSurface()
    {
        var surface = McpToolInventory.Names().ToHashSet(StringComparer.Ordinal);

        RemovedToolNames.Map.Keys.Where(surface.Contains).ShouldBeEmpty();
    }

    /// <summary>A replacement named as a tool is one this server has.</summary>
    [Fact]
    public void Replacements_AreOnTheCurrentSurface()
    {
        var surface = McpToolInventory.Names().ToHashSet(StringComparer.Ordinal);

        RemovedToolNames.Map.Values.Select(r => r.Tool).OfType<string>().Where(tool => !surface.Contains(tool)).ShouldBeEmpty();
    }

    /// <summary>
    ///     The map and the changelog table that records the 2.0.0 rename are the same fact written
    ///     twice; this is what keeps them the same.
    /// </summary>
    [Fact]
    public void RenameMap_MatchesTheChangelogTable()
    {
        var changelog = File.ReadAllText(
            TestData.RepoFile("docs/changelog/2.0.0-mcp-tool-surface-renamed.md"));

        var expected = ParseRenameTable(changelog);

        expected.ShouldNotBeEmpty("the changelog's rename table matched nothing — has its format changed?");

        var actual = RenamedToolNames.Map.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        var missing = expected.Except(actual).ToList();
        var extra = actual.Except(expected).ToList();

        missing.ShouldBeEmpty(
            $"the 2.0.0 changelog renames these tools, the map does not: {Format(missing)}");
        extra.ShouldBeEmpty(
            $"the map renames tools the 2.0.0 changelog does not record: {Format(extra)}");
    }

    private static string Format(IEnumerable<KeyValuePair<string, string>> pairs) =>
        string.Join(", ", pairs.Select(pair => $"'{pair.Key}'->'{pair.Value}'"));

    /// <summary>
    ///     Reads the changelog's old-to-new table. A row pairs its names positionally
    ///     (<c>memory_ingest_file</c>, <c>memory_ingest_directory</c> against <c>ingest_file</c>,
    ///     <c>ingest_directory</c>); one new name for several old ones maps all of them onto it
    ///     (<c>memory_get</c> and <c>code_get</c> both became <c>get_entry</c>); a leading
    ///     underscore continues the previous name's prefix (<c>_status</c> after
    ///     <c>memory_workspace_begin</c> is <c>memory_workspace_status</c>).
    /// </summary>
    private static Dictionary<string, string> ParseRenameTable(string changelog)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match row in Regex.Matches(changelog, @"^\|(.+)\|$", RegexOptions.Multiline))
        {
            var cells = row.Groups[1].Value.Split('|', StringSplitOptions.TrimEntries);
            if (cells.Length != 2)
            {
                continue;
            }

            var oldNames = Names(cells[0]);
            var newNames = Names(cells[1]);
            if (oldNames.Count == 0 || newNames.Count == 0)
            {
                continue;
            }

            if (newNames.Count == 1)
            {
                foreach (var oldName in oldNames)
                {
                    map[oldName] = newNames[0];
                }
            }
            else
            {
                for (var index = 0; index < oldNames.Count && index < newNames.Count; index++)
                {
                    map[oldNames[index]] = newNames[index];
                }
            }
        }

        return map;
    }

    /// <summary>The backticked names in one table cell, with the leading-underscore shorthand expanded.</summary>
    private static List<string> Names(string cell)
    {
        var names = new List<string>();
        foreach (Match name in Regex.Matches(cell, @"`([^`]+)`"))
        {
            var value = name.Groups[1].Value;
            if (value.StartsWith('_') && names.Count > 0)
            {
                var previous = names[^1];
                var lastUnderscore = previous.LastIndexOf('_');
                value = lastUnderscore < 0 ? value : string.Concat(previous[..(lastUnderscore + 1)], value[1..]);
            }

            names.Add(value);
        }

        return names;
    }
}
