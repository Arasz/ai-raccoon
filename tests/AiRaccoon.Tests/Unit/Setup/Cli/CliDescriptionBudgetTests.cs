using System.CommandLine;
using AiRaccoon.Setup.Cli;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup.Cli;

/// <summary>
///     ADR-0167's budget, as a gate: every description a help list renders is one line — at most
///     <see cref="MaxDescriptionLength" /> characters, with no parenthetical. Long help is not help:
///     a listed entry that wraps four times pushes the verb beside it off the screen, which is what
///     made the surface unreadable in the first place. The budget is a ratchet — an ADR raises it,
///     never a single long description.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public class CliDescriptionBudgetTests
{
    /// <summary>The ceiling ADR-0167 records: the length of the tool-description contract's longest line.</summary>
    private const int MaxDescriptionLength = 107;

    [Fact]
    public void EveryListedDescription_FitsTheBudget()
    {
        var over = Listed()
            .Where(entry => entry.Description.Length > MaxDescriptionLength)
            .Select(entry => $"{entry.Path} — {entry.Description.Length} chars")
            .ToArray();

        over.ShouldBeEmpty($"a listed description is at most {MaxDescriptionLength} characters");
    }

    [Fact]
    public void EveryListedDescription_IsFreeOfParentheses()
    {
        var parenthetical = Listed()
            .Where(entry => entry.Description.Contains('(', StringComparison.Ordinal))
            .Select(entry => entry.Path)
            .ToArray();

        parenthetical.ShouldBeEmpty("a parenthetical moves a default or a caveat into the line nobody finishes");
    }

    [Fact]
    public void EveryListedDescription_IsPresent()
    {
        var missing = Listed()
            .Where(entry => string.IsNullOrWhiteSpace(entry.Description))
            .Select(entry => entry.Path)
            .ToArray();

        missing.ShouldBeEmpty("a command or option with no description is a name the reader has to guess at");
    }

    /// <summary>
    ///     Every entry a help list prints: each command, and each visible option of each command. A
    ///     positional argument is not listed — it appears in the `Arguments:` block of the one leaf
    ///     that takes it, where the usage line already carries its name. Derived from the tree, so a
    ///     new verb or option is covered the moment it exists.
    /// </summary>
    private static IEnumerable<(string Path, string Description)> Listed() => Walk(CliCommandTree.BuildFullRootCommand(), "racmem");

    private static IEnumerable<(string Path, string Description)> Walk(Command command, string path)
    {
        yield return (path, command.Description ?? string.Empty);

        foreach (var option in command.Options.Where(option => !option.Hidden))
        {
            yield return ($"{path} {option.Name}", option.Description ?? string.Empty);
        }

        foreach (var child in command.Children.OfType<Command>())
        {
            foreach (var entry in Walk(child, $"{path} {child.Name}"))
            {
                yield return entry;
            }
        }
    }
}
