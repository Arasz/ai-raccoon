using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Docs;

/// <summary>
///     ADR-0159: live docs tell users to run <c>racmem</c>. The literal <c>ai-raccoon</c> may stay in
///     them only where it is a kept contract or the old name on purpose, listed below with a reason.
///     History (ADRs, changelog, work notes, plans, reviews, research, QA sessions) and the move guide
///     are outside this scan.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LiveDocsNameTests
{
    private const string Literal = "ai-raccoon";

    private sealed record Allowed(string Pattern, string Reason);

    private static readonly string[] LiveFiles =
    [
        "README.md",
        "SECURITY.md",
        "docs/features/encryption-bitwarden/spec.json",
        "docs/features/encryption-bitwarden/encryption-bitwarden.feature",
    ];

    private static readonly string[] LiveFolders = ["docs/how-to", "docs/reference", "docs/tutorials", "docs/explanation"];

    private static readonly string[] Excluded =
    [
        "docs/how-to/move-from-ai-raccoon-to-racmem.md",
        "docs/reference/breaking-changes.md",
        "docs/reference/whats-new-history.md",
    ];

    private static readonly Allowed[] Allowlist =
    [
        new("`ai-raccoon`, or the preview package `arasz.ai-raccoon`", "the migration text names the old packages"),
        new(".ai-raccoon", "data directory name"),
        new("ai-raccoon.ignore", "user-repository ignore file name"),
        new("ai-raccoon.manifest.json", "embedding model manifest file name"),
        new("ai-raccoon-ignore-template", "file name of the ignore template"),
        new("ai-raccoon-db-key", "key-derivation label; changing it makes encrypted banks unreadable"),
        new("ai-raccoon-sync-auth", "sync blob authentication key info"),
        new("ai-raccoon: ", "internal diagnostic prefix the binary still prints"),
        new("ai-raccoon-integrations", "name of the separate skills repository"),
        new("configure-ai-raccoon-server", "file name of the server how-to"),
        new("get-started-with-ai-raccoon", "file name of the tutorial"),
        new("\"ai-raccoon\":", "MCP server entry key in generated config"),
        new("mcp add ai-raccoon", "Hermes server key"),
        new("`ai-raccoon` server", "the server key, as the agent names it"),
        new("(`ai-raccoon`) that", "fixed product identity string in the server contract"),
        new("$TMPDIR/ai-raccoon/", "temp directory name"),
        new("move-from-ai-raccoon-to-racmem", "file name of the move guide"),
        new("Move from ai-raccoon to racmem", "title of the move guide"),
        new("uninstall `ai-raccoon`", "the move instruction names the old tool"),
        new("from `ai-raccoon`", "the migration heading names the old tool"),
    ];

    [Fact]
    public void Literal_AppearsInLiveDocsOnlyWhereAllowlisted()
    {
        var root = RepositoryRoot();
        var offenders = new List<string>();
        foreach (var relative in LiveDocFiles(root))
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(Path.Combine(root, relative)))
            {
                lineNumber++;
                if (!line.Contains(Literal, StringComparison.Ordinal))
                {
                    continue;
                }

                var remainder = Allowlist.Aggregate(line, (text, entry) => text.Replace(entry.Pattern, string.Empty, StringComparison.Ordinal));
                if (remainder.Contains(Literal, StringComparison.Ordinal))
                {
                    offenders.Add($"{relative}:{lineNumber}: {line.Trim()}");
                }
            }
        }

        offenders.ShouldBeEmpty("ADR-0159: a live doc says racmem, or the kept contract is allowlisted with a reason.");
    }

    [Fact]
    public void EveryAllowlistEntry_MatchesSomething()
    {
        var root = RepositoryRoot();
        var text = LiveDocFiles(root).Select(f => File.ReadAllText(Path.Combine(root, f))).ToArray();
        foreach (var entry in Allowlist)
        {
            entry.Reason.ShouldNotBeNullOrWhiteSpace();
            text.Any(t => t.Contains(entry.Pattern, StringComparison.Ordinal))
                .ShouldBeTrue($"allowlist entry '{entry.Pattern}' matches nothing; delete it");
        }
    }

    private static IEnumerable<string> LiveDocFiles(string root)
    {
        var folderFiles = LiveFolders.SelectMany(folder => Directory
            .EnumerateFiles(Path.Combine(root, folder), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".md", StringComparison.Ordinal) || f.EndsWith(".ignore", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/')));
        return LiveFiles.Concat(folderFiles).Where(f => !Excluded.Contains(f)).Order(StringComparer.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AiRaccoon.slnx")))
        {
            dir = dir.Parent;
        }

        dir.ShouldNotBeNull("AiRaccoon.slnx not found above the test binary");
        return dir.FullName;
    }
}
