using System.Text.Json;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Sharing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup.Cli;

/// <summary>
///     `share candidates list|reject` is a thin client over <see cref="IPromotionCandidates" />: the
///     parsed options reach the service unchanged and its result is printed.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ShareCandidatesCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task List_PassesTheOptions_AndPrintsTheRowsAsJson()
    {
        var candidates = new FakeCandidates
        {
            Rows = [new PromotionCandidate("acme", "h1", "memory://acme/h1", "a durable fact", null, 3.5, ["durable"], 1, 2)]
        };

        var stdout = await RunAsync(candidates, "share", "candidates", "list", "--project-id", "acme", "--limit", "5", "--full");

        candidates.Listed.ShouldBe(new ListCall("acme", 5, true, false));
        using var json = JsonDocument.Parse(stdout);
        var row = json.RootElement.GetProperty("rows").EnumerateArray().ShouldHaveSingleItem();
        row.GetProperty("hash").GetString().ShouldBe("h1");
        row.GetProperty("score").GetDouble().ShouldBe(3.5);
    }

    [Fact]
    public async Task List_WithAllProjects_PassesNoProjectId()
    {
        var candidates = new FakeCandidates();

        await RunAsync(candidates, "share", "candidates", "list", "--all-projects");

        candidates.Listed.ShouldBe(new ListCall(null, 50, false, true));
    }

    [Fact]
    public async Task Reject_PassesTheHash_AndPrintsTheCount()
    {
        var candidates = new FakeCandidates { Rejected = 1 };

        var stdout = await RunAsync(candidates, "share", "candidates", "reject", "--project-id", "acme", "--hash", "h1");

        candidates.RejectedCall.ShouldBe(new RejectCall("acme", "h1"));
        stdout.ShouldContain("rejected 1 candidate(s)");
    }

    private static async Task<string> RunAsync(FakeCandidates candidates, params string[] argv)
    {
        CliArgs.TryParse(argv, out var parsed).ShouldBeTrue();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var streams = new StandardStreams(TextReader.Null, stdout, stderr);
        var commands = new ShareCommands(candidates);

        var exit = argv[2] == "list"
            ? await commands.ListCandidatesAsync(parsed!.ParsedCliArgs, streams, Ct)
            : await commands.RejectCandidatesAsync(parsed!.ParsedCliArgs, streams, Ct);

        exit.ShouldBe(0, $"stderr: {stderr}");
        return stdout.ToString();
    }

    private readonly record struct ListCall(string? ProjectId, int Limit, bool IncludeFullValue, bool AllProjects);

    private readonly record struct RejectCall(string ProjectId, string? Hash);

    private sealed class FakeCandidates : IPromotionCandidates
    {
        public IReadOnlyList<PromotionCandidate> Rows { get; init; } = [];

        public int Rejected { get; init; }

        public ListCall? Listed { get; private set; }

        public RejectCall? RejectedCall { get; private set; }

        public Task<PromotionCandidateList> ListAsync(string? projectId, int limit, bool includeFullValue, bool allProjects,
            CancellationToken ct = default)
        {
            Listed = new ListCall(projectId, limit, includeFullValue, allProjects);
            return Task.FromResult(new PromotionCandidateList(Rows));
        }

        public Task<PromotionRejectResult> RejectAsync(string projectId, string? hash, CancellationToken ct = default)
        {
            RejectedCall = new RejectCall(projectId, hash);
            return Task.FromResult(new PromotionRejectResult(Rejected));
        }
    }
}
