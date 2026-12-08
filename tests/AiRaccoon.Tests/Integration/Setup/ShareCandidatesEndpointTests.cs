using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Projects;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Settings;
using AiRaccoon.Setup;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Sharing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using xRetry.v3;
using Xunit;

namespace AiRaccoon.Tests.Integration.Setup;

/// <summary>
///     `share candidates list|reject` reach the server's propose tier through the CLI's own client,
///     so the CLI never opens the bank (ADR-0075).
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class ShareCandidatesEndpointTests : IAsyncLifetime
{
    private const string Token = "share-candidates-endpoint-token";
    private const string Project = "6a1d2c3b-5a6e-4b7c-8d9e-0f1a2b3c4d5e";

    private readonly string _dataRoot = TestData.CreateTempRoot("ai-raccoon-share-candidates-endpoint");
    private WebApplication _app = null!;
    private ServerSettingsStore _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var options = new InfrastructureOptions { DataRoot = _dataRoot, Scope = InstallScope.User };
        _app = McpServerSetup.CreateWebHost(new ServerConfig(0, McpTransport.Http, options) { McpToken = Token });
        await _app.StartAsync(Ct);
        _client = new ServerSettingsStore(new HttpClient { BaseAddress = new Uri(_app.Urls.First()) }, Token,
            CliSettingsBackend.RequestDeadline);
        await _app.Services.GetRequiredService<IProjectRegistry>().RegisterAsync(Project, null, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        TestData.DeleteTempRoot(_dataRoot);
    }

    [RetryFact]
    public async Task List_ReturnsTheQueuedCandidates_AndRejectRemovesThem()
    {
        var hash = await QueueAsync("A durable rule: always pin GitHub actions to a full commit SHA.");

        var listed = await _client.ListAsync(Project, 50, false, false, Ct);
        listed.Rows.ShouldHaveSingleItem().Hash.ShouldBe(hash);

        var rejected = await _client.RejectAsync(Project, hash, Ct);

        rejected.Rejected.ShouldBe(1);
        (await _client.ListAsync(Project, 50, false, false, Ct)).Rows.ShouldBeEmpty();
    }

    [RetryFact]
    public async Task List_WithoutAProjectOrAllProjects_IsRefusedWithTheReason()
    {
        var refusal = await Should.ThrowAsync<SharingRefusedException>(() => _client.ListAsync(null, 50, false, false, Ct));

        refusal.Message.ShouldContain("a project id is required unless every project's queue is asked for");
        refusal.Kind.ShouldBe("invalid-argument");
        CliFailureErrorCode.For(refusal).ShouldBe(ErrorCode.Usage.InvalidValue);
    }

    [RetryFact]
    public async Task List_ZeroLimit_IsAnInvalidValue_NotAnUnusableResponse()
    {
        var refusal = await Should.ThrowAsync<SharingRefusedException>(() => _client.ListAsync(Project, 0, false, false, Ct));

        CliFailureErrorCode.For(refusal).ShouldBe(ErrorCode.Usage.InvalidValue);
    }

    [RetryFact]
    public async Task Reject_AnUnregisteredProject_KeepsTheRefusalKind()
    {
        var refusal = await Should.ThrowAsync<SharingRefusedException>(() =>
            _client.RejectAsync("7b2e3d4c-6b7f-4c8d-9e0f-1a2b3c4d5e6f", null, Ct));

        refusal.Kind.ShouldBe("project-not-registered");
        CliFailureErrorCode.For(refusal).ShouldBe(ErrorCode.Usage.ProjectUnknown);
    }

    [RetryFact]
    public async Task Reject_AnUnknownHash_ReportsNothingRejected() => (await _client.RejectAsync(Project, "no-such-hash", Ct)).Rejected.ShouldBe(0);

    private async Task<string> QueueAsync(string content)
    {
        var memory = _app.Services.GetRequiredService<IMemoryStore>();
        var entry = await memory.WriteAsync(new MemoryWriteRequest(Project, content), Ct);
        await _app.Services.GetRequiredService<IPromotionQueue>().ProposeAsync(Project,
            [new QueueCandidate(entry.Hash, entry.Path, entry.Value, null, 3.5, ["durable"])], Ct);
        return entry.Hash;
    }
}
