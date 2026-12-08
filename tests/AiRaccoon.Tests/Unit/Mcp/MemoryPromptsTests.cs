using System.Text.RegularExpressions;
using AiRaccoon.Prompts;
using AiRaccoon.Tools;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     The two prompts are rituals, not manuals: the order to do things in, in the parameter names
///     the tools actually declare. Mechanics belong to the tool descriptions (ADR-0165), so a
///     prompt that restates them, or that names a tool this server no longer exports, is a gate.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public class MemoryPromptsTests
{
    /// <summary>Both prompts together — a ratchet: lower it when the rituals shrink.</summary>
    private const int PromptBudget = 2_600;

    private readonly MemoryPrompts _prompts = new();

    [Fact]
    public void MemoryUsageGuide_WithoutProjectId_StatesProjectIdIsRequired()
    {
        var guide = _prompts.MemoryUsageGuide();

        guide.ShouldContain("projectId");
        guide.ShouldContain("workspace");
        guide.ShouldContain("share_memory");
        guide.ShouldContain("scope=all");
    }

    [Fact]
    public void MemoryUsageGuide_WithProjectId_NamesTheProject()
    {
        var guide = _prompts.MemoryUsageGuide("acme");

        guide.ShouldContain("acme");
        guide.ShouldContain("projectId=acme");
    }

    [Fact]
    public void MemoryUsageGuide_TeachesMemoryFirstRetrievalLadder()
    {
        var guide = _prompts.MemoryUsageGuide();

        guide.ShouldContain("Search memory first");
        guide.ShouldContain("web search");
        guide.ShouldContain("write the finding back");
    }

    /// <summary>The two arguments an agent cannot infer from the ritual: attribution, and the usage loop.</summary>
    [Fact]
    public void MemoryUsageGuide_NamesTheRequiredSessionAndTheUsageLoop()
    {
        var guide = _prompts.MemoryUsageGuide();

        guide.ShouldContain("sessionId", customMessage: "query refuses a call without a sessionId");
        guide.ShouldContain("record_usage", customMessage: "without it the search-quality statistics stay empty");
        guide.ShouldContain("correlationId");
    }

    [Fact]
    public void MemoryUsageGuide_TeachesWatchUsage()
    {
        var guide = _prompts.MemoryUsageGuide();

        guide.ShouldContain("add_watch");
        guide.ShouldContain("get_watch_status");
    }

    [Fact]
    public void WorkspaceConsolidationGuide_ListsTheRitualSteps()
    {
        var guide = _prompts.WorkspaceConsolidationGuide("ws-1", "acme");

        guide.ShouldContain("ws-1");
        guide.ShouldContain("get_workspace_status");
        guide.ShouldContain("close_workspace");
        guide.ShouldContain("share_memory");
    }

    /// <summary>
    ///     A parameter is written the way the schema declares it: camelCase. The snake_case
    ///     vocabulary survives only inside tool names such as <c>save_project_id_token</c>.
    /// </summary>
    [Fact]
    public void NoPrompt_SpellsAParameterInSnakeCase()
    {
        foreach (var guide in AllTexts())
        {
            foreach (Match match in Regex.Matches(guide, @"\b(project|workspace|session|correlation|task|request|decision|edge|replacement|expected|ttl)_[a-z]+\b"))
            {
                McpToolInventory.Names().ShouldContain(match.Value,
                    customMessage: $"'{match.Value}' is not a tool name, so it is a snake_case parameter in a guide that calls camelCase tools");
            }
        }
    }

    /// <summary>
    ///     A guide that still names a removed tool teaches a call the server refuses. The removed
    ///     names are read from the table that carries their replacements, not restated here.
    /// </summary>
    [Fact]
    public void NoPrompt_NamesAToolThatThisServerNoLongerExports()
    {
        foreach (var guide in AllTexts())
        {
            foreach (var removed in RemovedToolNames.Map.Keys)
            {
                guide.ShouldNotContain(removed, customMessage: $"'{removed}' was removed in {RemovedToolNames.RemovedInVersion}");
            }
        }
    }

    [Fact]
    public void BothPrompts_FitTheirBudget()
    {
        var texts = new[] { _prompts.MemoryUsageGuide(), _prompts.WorkspaceConsolidationGuide() };
        var total = texts.Sum(guide => guide.Length);
        total.ShouldBeLessThanOrEqualTo(PromptBudget, $"the prompts declare {total} characters");
    }

    /// <summary>A project id or workspace id in the text must not lengthen it past the budget.</summary>
    [Fact]
    public void TemplatedPrompts_StayWithinTheBudget()
    {
        var texts = new[] { _prompts.MemoryUsageGuide("acme-corporation"), _prompts.WorkspaceConsolidationGuide("ws-0123456789", "acme-corporation") };
        texts.Sum(guide => guide.Length).ShouldBeLessThanOrEqualTo(PromptBudget + 100);
    }

    private IEnumerable<string> AllTexts() =>
        [_prompts.MemoryUsageGuide(), _prompts.MemoryUsageGuide("acme"), _prompts.WorkspaceConsolidationGuide(), _prompts.WorkspaceConsolidationGuide("ws-1", "acme")];
}
