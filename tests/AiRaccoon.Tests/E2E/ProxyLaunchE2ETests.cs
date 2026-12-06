using AiRaccoon.Core.Setup;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Maintenance;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Shouldly;
using Xunit;
using xRetry.v3;
using AiRaccoon.Tests.TestHelpers;

namespace AiRaccoon.Tests.E2E;

/// <summary>
///     What a bare `ai-raccoon` launch does after ADR-0020: relay to one HTTP backend without
///     resolving a key, opening the bank or loading a model of its own.
/// </summary>
[Trait(TestCategories.Category, TestCategories.E2E)]
[Trait(TestCategories.Speed, TestCategories.Nightly)]
[Collection(E2ETestCollection.Name)]
public sealed class ProxyLaunchE2ETests : IAsyncLifetime
{
    /// <summary>Only stops a hang from wedging the run; the assertions are the exit code and stderr.</summary>
    private static readonly TimeSpan HardCap = TimeSpan.FromSeconds(60);

    private readonly string _root = TestData.CreateTempRoot("proxy-launch");
    private IHost _backend = null!;
    private int _port;

    private IAsyncDisposable? _envGate;

    public async ValueTask InitializeAsync()
    {
        // Reader of the env gate (docs/adr/0066): this class stands up the real host.
        _envGate = await TestData.HoldEnvGateAsync(TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        _port = lease.Port;
        // A11: the backend must serve the same root the proxy launches against and hold its
        // identity key, or the acquire cannot prove it and falls back for the wrong reason.
        var options = TestData.CreateInfrastructureOptions(_root);
        await TestData.SeedBankAsync(options, TestContext.Current.CancellationToken);
        await new McpTokenFile(_root).EnsureAsync(TestContext.Current.CancellationToken);
        (await new IdentityKeyFile(options).EnsureAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        _backend = McpServerSetup.CreateServerHost(new ServerConfig(_port, McpTransport.Http, options));
        lease.ReleaseForBind();
        await _backend.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_envGate is not null)
        {
            await _envGate.DisposeAsync();
            _envGate = null;
        }

        await _backend.StopAsync(CancellationToken.None);
        if (_backend is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }

        Delete(_root);
    }

    /// <summary>
    ///     The proxy's own data root holds a bank no key can open. It still answers, and the file is
    ///     untouched: the key resolve and decrypt probe the in-process server pays are never run.
    /// </summary>
    /// <remarks>
    ///     Quiesces the in-process BACKEND before overwriting the bank (#692): <see cref="IHost.StartAsync" />
    ///     returns as soon as <see cref="BankMaintenanceHostedService" />'s startup pass is kicked off, not
    ///     once it finishes (BackgroundService semantics) — an overwrite that races ahead of that pass's own
    ///     checkpoint leaves the seed's still-open WAL frames sitting next to the garbage this test wrote,
    ///     and when the checkpoint finally runs it merges those frames back into the file, "restoring" valid
    ///     content and failing the byte comparison for a reason that has nothing to do with the proxy under
    ///     test. Waiting for <see cref="BankMaintenanceHostedService.Ticks" /> to reach 1 is the direct
    ///     evidence that pass (checkpoint, then jobs, then a second checkpoint if any job ran) is done; the
    ///     WAL-empty assertion right after is the same evidence read from the file the checkpoint acts on.
    ///     The only other window this could reopen in is the 15s on-demand poll
    ///     (<see cref="BankMaintenanceHostedService.OnDemandPollInterval" />) — safe here because that loop
    ///     never calls the checkpoint pragma at all (<c>RunOnDemandPollLoopAsync</c> only runs due jobs), so
    ///     it cannot restore file content even if it wakes before this method returns.
    /// </remarks>
    [RetryFact]
    public async Task BareLaunch_DoesNotOpenTheBank()
    {
        var bank = SqliteConnectionFactory.BankPathFor(
            new InfrastructureOptions { DataRoot = _root, Scope = InstallScope.User });
        Directory.CreateDirectory(Path.GetDirectoryName(bank)!);

        var maintenance = _backend.Services.GetServices<IHostedService>()
            .OfType<BankMaintenanceHostedService>().Single();
        await maintenance.Ticks.WaitAsync(1, TestContext.Current.CancellationToken);
        var walPath = $"{bank}-wal";
        (File.Exists(walPath) ? new FileInfo(walPath).Length : 0)
            .ShouldBe(0L, "the startup maintenance pass must have nothing left to checkpoint before the overwrite below races it");

        var garbage = RandomNumberGenerator.GetBytes(4096);
        await File.WriteAllBytesAsync(bank, garbage, TestContext.Current.CancellationToken);

        // Byte check alone is blind to a read-only open that fails without writing anything
        // (opening a garbage file throws before any write); the trace proves the proxy process
        // never even tried.
        var bankOpenTrace = Path.Combine(_root, "bank-open-trace.txt");
        Environment.SetEnvironmentVariable(BankOpenObservation.TraceFileEnvVar, bankOpenTrace);
        try
        {
            await using var client = await AiRaccoonProcess.ConnectAsync(
                ["--data-root", _root, "--port", _port.ToString()], TestContext.Current.CancellationToken);
            var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

            tools.ShouldNotBeEmpty();
            (await File.ReadAllBytesAsync(bank, TestContext.Current.CancellationToken)).ShouldBe(garbage);
            File.Exists(bankOpenTrace).ShouldBeFalse(
                "the proxy process must never open a SQLite connection to the bank (ADR-0020)");
        }
        finally
        {
            Environment.SetEnvironmentVariable(BankOpenObservation.TraceFileEnvVar, null);
        }
    }

    /// <summary>The proxy relays the backend's surface and identity, never one of its own.</summary>
    [RetryFact]
    public async Task BareLaunch_RelaysTheBackendSurfaceAndIdentity()
    {
        await using var direct = await ConnectDirectlyAsync();

        await using var client = await AiRaccoonProcess.ConnectAsync(
            ["--data-root", _root, "--port", _port.ToString()], TestContext.Current.CancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var expected = await direct.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        tools.Select(tool => tool.Name).OrderBy(name => name)
            .ShouldBe(expected.Select(tool => tool.Name).OrderBy(name => name));
        // Protocol 2026-07-28 stamps the LOCAL ServerInfo over the relayed one, so this fails
        // unless the proxy adopts the backend's identity as its own.
        JsonSerializer.Serialize(client.ServerInfo).ShouldBe(JsonSerializer.Serialize(direct.ServerInfo));
    }

    /// <summary>
    ///     No in-process fallback, ever (ADR-0020): a backend that cannot start ends the process with
    ///     one actionable line, because a silent fallback would reinstate the fan-out unobserved.
    /// </summary>
    [RetryFact]
    public async Task WhenTheBackendCannotStart_ItFailsLoudly()
    {
        var root = TestData.CreateTempRoot("proxy-no-backend");
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        try
        {
            // The spawned `serve` opens this bank and cannot; nothing is listening on the port either.
            var bank = SqliteConnectionFactory.BankPathFor(
                new InfrastructureOptions { DataRoot = root, Scope = InstallScope.User });
            await File.WriteAllBytesAsync(bank, RandomNumberGenerator.GetBytes(4096),
                TestContext.Current.CancellationToken);

            lease.ReleaseForBind();
            var run = await RaccoonProcess.RunAsync(
                ["--data-root", root, "--port", port.ToString(CultureInfo.InvariantCulture)],
                HardCap, TestContext.Current.CancellationToken);

            run.ExitCode.ShouldBe(ErrorCode.Reach.BackendUnavailable);
            // Attach-or-start: nothing listened, so the launch tried the configured port and the
            // spawned `serve` could not open the bank there.
            run.Stderr.ShouldContain("no MCP backend at");
            run.Stderr.ShouldContain($"serve exit {ErrorCode.Bank.Corrupted}");
            run.Stderr.ShouldContain("no in-process fallback exists");
            run.Stderr.ShouldContain($"{ToolName.Command} serve --port");
        }
        finally
        {
            Delete(root);
        }
    }

    private Task<McpClient> ConnectDirectlyAsync() =>
        McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Name = "proxy-launch-direct",
                    Endpoint = new Uri($"http://127.0.0.1:{_port}/mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp
                },
                NullLoggerFactory.Instance),
            cancellationToken: TestContext.Current.CancellationToken);

    private static void Delete(string root)
    {
        TestData.DeleteTempRoot(root);
    }
}
