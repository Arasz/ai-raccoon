using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Observability;
using AiRaccoon.Tests.Integration.Observability;
using AiRaccoon.Tests.TestHelpers;
using ModelContextProtocol.Client;
using Shouldly;
using xRetry.v3;
using Xunit;

namespace AiRaccoon.Tests.E2E;

/// <summary>
///     Proves the launch-identity flags end-to-end: --install-scope=project (the factory's
///     InstallScope ctor arg, mirroring the real entry point's flag) makes the server build the
///     bank for the project scope, not via env vars. Plus the removal gate (T8) and the
///     proxy-child full-surface oracle (T9): no in-process server exists anymore.
/// </summary>
[Trait(TestCategories.Category, TestCategories.E2E)]
[Trait(TestCategories.Speed, TestCategories.Nightly)]
[Collection(E2ETestCollection.Name)]
public class McpServerLaunchArgsE2ETests : IAsyncLifetime
{
    /// <summary>Only stops a hang from wedging the run; the assertions are the exit code and stderr.</summary>
    private static readonly TimeSpan HardCap = TimeSpan.FromSeconds(60);

    /// <summary>How long a cold spawn gets to name its pid on /observability before teardown gives up.</summary>
    private static readonly TimeSpan PidLookupDeadline = TimeSpan.FromSeconds(10);

    /// <summary>How long the daemon gets to die once killed, before teardown calls it stuck.</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private McpClient _client = null!;
    private McpServerFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        await TestData.CreateBundledModel().EnsureAsync(TestContext.Current.CancellationToken);
        _factory = new McpServerFactory(InstallScope.Project) { Projects = ["acme"] };
        _client = await _factory.CreateClientAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        await _factory.DisposeAsync();
    }

    [RetryFact]
    public async Task InstallScope_ProjectFlag_BankLivesUnderDataRootAiRaccoonDir()
    {
        // Any tool call opens the bank; stats is the lightest.
        await _client.CallToolAsync("get_store_statistics", new Dictionary<string, object?> { ["projectId"] = "acme" },
            null, null, CancellationToken.None);

        File.Exists(Path.Combine(_factory.DataRoot, ".ai-raccoon", "memory.db")).ShouldBeTrue();
        File.Exists(Path.Combine(_factory.DataRoot, "memory.db")).ShouldBeFalse();
    }

    /// <summary>
    ///     T8 — the removal gate: --transport stdio is rejected with the ruled hint (exit 9) and
    ///     starts nothing — no listener on the passed port, no bank, no token, nothing on stdout
    ///     (drained pipes). No default-port probe: an always-on dev backend may legitimately hold
    ///     7721, so that clause failed off the product's own behavior.
    /// </summary>
    [RetryFact]
    public async Task RemovedStdioTransport_IsRejectedWithHint_AndStartsNothing()
    {
        var dataRoot = TestData.CreateTempRoot("removed-stdio");
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        try
        {
            lease.ReleaseForBind();
            var run = await RaccoonProcess.RunAsync(
                ["--transport", "stdio", "--data-root", dataRoot, "--port", port.ToString(CultureInfo.InvariantCulture)],
                HardCap, TestContext.Current.CancellationToken);

            run.ExitCode.ShouldBe(ErrorCode.Usage.RemovedTransport, "a removed value names its own case, not unparseable argv");
            run.Stderr.ShouldContain("--transport");
            run.Stderr.ShouldContain("stdio");
            run.Stderr.ShouldContain("proxy");
            run.Stderr.ShouldContain("serve");
            run.Stdout.ShouldBeEmpty();
            (await TestData.CreateServerProbe().RespondsAsync(port, TestContext.Current.CancellationToken))
                .ShouldBeFalse();

            File.Exists(Path.Combine(dataRoot, "memory.db")).ShouldBeFalse();
            File.Exists(new McpTokenFile(dataRoot).Path).ShouldBeFalse();
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    /// <summary>
    ///     T9 — successor of the deleted ExplicitStdio_StillServesTheFullToolSurfaceInProcess
    ///     (P2/ADR-0020): the bare launch is a proxy child on a real stdio pipe that auto-starts
    ///     its backend. The differential oracle is the product's own derived surface
    ///     (<see cref="RegisteredTools" />): every registered tool must answer over the pipe,
    ///     and the backend must have minted its gate token under the same root.
    /// </summary>
    [RetryFact]
    public async Task BareLaunch_ServesTheFullToolSurfaceOverARealPipe()
    {
        // F39: the auto-launch refuses a non-default root with no bank, so the bank the backend serves exists first.
        var dataRoot = await TestData.CreateTempRootWithBankAsync("proxy-full-surface", TestContext.Current.CancellationToken);
        await TelemetryServerHost.SeedProjectRegistrationAsync(dataRoot, "acme", TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        try
        {
            await using var client = await AiRaccoonProcess.ConnectAsync(
                ["--data-root", dataRoot, "--port", port.ToString(CultureInfo.InvariantCulture)],
                TestContext.Current.CancellationToken);

            var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
            var result = await client.CallToolAsync("get_store_statistics",
                new Dictionary<string, object?> { ["projectId"] = "acme" },
                cancellationToken: TestContext.Current.CancellationToken);

            tools.Select(tool => tool.Name).OrderBy(name => name, StringComparer.Ordinal)
                .ShouldBe(RegisteredTools.Names());
            result.IsError.ShouldNotBe(true);
            // The auto-started backend opened its own bank under the same root and minted the
            // gate token strictly before it bound — a proxy that never started one serves nothing.
            File.Exists(Path.Combine(dataRoot, "memory.db")).ShouldBeTrue();
            File.Exists(new McpTokenFile(dataRoot).Path).ShouldBeTrue();
        }
        finally
        {
            // The instance the proxy started on the configured port is shared, so the proxy does
            // not stop it on shutdown; this stop is belt-and-braces, so a proxy that died early
            // cannot hold the bank past teardown.
            await StopSpawnedBackendAsync(port, dataRoot);
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    /// <summary>Kills the daemon the proxy auto-started, via the pid /observability reports.</summary>
    private static async Task StopSpawnedBackendAsync(int port, string dataRoot)
    {
        var pid = await FindBackendPidAsync(port);
        if (pid is null)
        {
            return;
        }

        Process backend;
        try
        {
            backend = Process.GetProcessById(pid.Value);
        }
        catch (ArgumentException)
        {
            return; // retired between the lookup and the kill
        }

        using (backend)
        {
            if (!await RaccoonProcess.KillTreeAndWaitAsync(backend, ExitWait, CancellationToken.None))
            {
                throw new InvalidOperationException(
                    $"the spawned serve (pid {pid}) survived kill, so it still holds port {port} and {dataRoot}");
            }
        }
    }

    private static async Task<int?> FindBackendPidAsync(int port)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        int? pid = null;
        await WaitByPolling.WaitForAsync(async () =>
            {
                try
                {
                    var info = await http.GetFromJsonAsync<ServerInfo>(
                        $"http://127.0.0.1:{port}/observability", JsonOptions, CancellationToken.None);
                    if (info is { Name: "ai-raccoon" })
                    {
                        pid = info.Pid;
                        return true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
                {
                    // Not listening yet, or not listening at all.
                }

                return false;
            }, WaitByPolling.DefaultFirstTick, WaitByPolling.DefaultMaxTick, PidLookupDeadline, TimeProvider.System,
            CancellationToken.None);

        return pid;
    }
}
