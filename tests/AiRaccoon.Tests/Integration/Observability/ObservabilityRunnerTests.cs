using AiRaccoon.Core.Setup;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sqlite.Encryption.Providers;
using AiRaccoon.Observability;
using AiRaccoon.Setup;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shouldly;
using AiRaccoon.Tests.Unit.Observability;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Observability;

/// <summary>
///     `serve observability &lt;kind&gt;` (ADR-0008): dials a live server's /observability
///     endpoint, prints the requested monitoring command with its PID filled in, and maps
///     every failure to an actionable stderr line, a non-zero exit, and empty stdout.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(ObservabilityCollection.Name)]
public sealed class ObservabilityRunnerTests : IDisposable
{
    private const string EndpointVar = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string ProtocolVar = "OTEL_EXPORTER_OTLP_PROTOCOL";

    private readonly string _dataRoot = TestData.CreateTempRoot("ai-raccoon-observability-runner");

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    [RetryFact]
    public async Task LiveServer_PrintsTheCountersCommand_WithTheServerPid()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        var host = McpServerSetup.CreateServerHost(Config(port));
        lease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var run = await RunObservabilityAsync("counters", port);

            run.Exit.ShouldBe(ErrorCode.Ok.Success);
            run.Stdout.ShouldBe($"{MonitoringCommandRenderer.RenderCounters(Environment.ProcessId)}{Environment.NewLine}");
            run.Stderr.ShouldBeEmpty();
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [RetryFact]
    public async Task LiveServer_PrintsTheTraceCommand_WithTheServerPid()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        var host = McpServerSetup.CreateServerHost(Config(port));
        lease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var run = await RunObservabilityAsync("trace", port);

            run.Exit.ShouldBe(ErrorCode.Ok.Success);
            run.Stdout.ShouldBe($"dotnet-trace collect -p {Environment.ProcessId} --providers {string.Join(',', OtlpNames.Sources)}{Environment.NewLine}");
            run.Stderr.ShouldBeEmpty();
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [RetryFact]
    public async Task LiveServer_PrintsTheBarePid()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        var host = McpServerSetup.CreateServerHost(Config(port));
        lease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var run = await RunObservabilityAsync("pid", port);

            run.Exit.ShouldBe(ErrorCode.Ok.Success);
            run.Stdout.ShouldBe($"{Environment.ProcessId}{Environment.NewLine}");
            run.Stderr.ShouldBeEmpty();
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [RetryFact]
    public async Task NoServerListening_ReturnsNothingListening_WithAStartHint()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;

        lease.ReleaseForBind(); // nothing bound to it
        var run = await RunObservabilityAsync("pid", port);

        run.Exit.ShouldBe(ErrorCode.Reach.NothingListening);
        run.Stdout.ShouldBeEmpty();
        run.Stderr.ShouldContain($"no server is listening on port {port}");
        run.Stderr.ShouldContain($"{ToolName.Command} serve --port {port}");
        run.Stderr.ShouldNotContain("   at ");
    }

    [RetryFact]
    public async Task ForeignListener_ReturnsForeignListener_WithNoStackTrace()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var holder = LoopbackPort.Occupy();
        var port = holder.Port;

        var run = await RunObservabilityAsync("pid", port);

        run.Exit.ShouldBe(ErrorCode.Port.ForeignListener);
        run.Stdout.ShouldBeEmpty();
        run.Stderr.ShouldContain($"port {port} is in use by another process");
        run.Stderr.ShouldContain($"it is not an {ToolName.Command} server");
        run.Stderr.ShouldNotContain("   at ");
    }

    [RetryFact]
    public async Task OtlpDisabled_ReturnsOtlpNotEnabled_AndWritesNothingToStdout()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        var host = McpServerSetup.CreateServerHost(Config(port));
        lease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var run = await RunObservabilityAsync("otlp", port);

            run.Exit.ShouldBe(ErrorCode.Server.OtlpNotEnabled);
            run.Stdout.ShouldBeEmpty();
            run.Stderr.ShouldContain($"OTLP export is not enabled on the server on port {port}");
            run.Stderr.ShouldContain("OTEL_EXPORTER_OTLP_ENDPOINT");
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [RetryFact]
    public async Task OtlpEnabled_PrintsTheEndpointOnStdout_AndTheProtocolOnStderr()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        var host = McpServerSetup.CreateServerHost(Config(port));
        lease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Environment.SetEnvironmentVariable(EndpointVar, "http://127.0.0.1:4317");
            Environment.SetEnvironmentVariable(ProtocolVar, "grpc");

            var run = await RunObservabilityAsync("otlp", port);

            run.Exit.ShouldBe(ErrorCode.Ok.Success);
            run.Stdout.ShouldBe($"http://127.0.0.1:4317{Environment.NewLine}");
            run.Stderr.ShouldContain("ai-raccoon: exporting OTLP over grpc");
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [RetryFact]
    public async Task AttachedSecondServe_StillReportsTheOwnerPid()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        await using var first = ServeHarness.Start(["--data-root", _dataRoot, "serve", "--port", port.ToString()]);
        await first.WaitForUrlAsync(TestContext.Current.CancellationToken);

        // Same root: the second serve proves the owner holds this root's identity key and exits 0.
        await using var second = ServeHarness.Start(["--data-root", _dataRoot, "serve", "--port", port.ToString()]);
        var secondExit = await second.Exit;
        secondExit.ShouldBe(ErrorCode.Ok.Success);

        var run = await RunObservabilityAsync("pid", port);

        run.Exit.ShouldBe(ErrorCode.Ok.Success);
        run.Stdout.ShouldBe($"{Environment.ProcessId}{Environment.NewLine}");

        var firstExit = await first.StopAsync();
        firstExit.ShouldBe(ErrorCode.Ok.Success);
    }

    [RetryFact]
    public async Task EveryFailurePath_WritesNothingToStdout()
    {
        await using var env = await AcquireCleanEnvAsync();

        using var noServerLease = LoopbackPort.Reserve();
        var noServerPort = noServerLease.Port;
        noServerLease.ReleaseForBind();
        var noServerRun = await RunObservabilityAsync("pid", noServerPort);
        noServerRun.Stdout.ShouldBeEmpty();

        using (var holder = LoopbackPort.Occupy())
        {
            var foreignRun = await RunObservabilityAsync("pid", holder.Port);
            foreignRun.Stdout.ShouldBeEmpty();
        }

        using var otlpLease = LoopbackPort.Reserve();
        var otlpDisabledPort = otlpLease.Port;
        var host = McpServerSetup.CreateServerHost(Config(otlpDisabledPort));
        otlpLease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var otlpRun = await RunObservabilityAsync("otlp", otlpDisabledPort);
            otlpRun.Stdout.ShouldBeEmpty();
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }

        using var oldServerLease = LoopbackPort.Reserve();
        var oldServerPort = oldServerLease.Port;
        oldServerLease.ReleaseForBind();
        var oldServer = await StartOldServerWithoutObservabilityAsync(oldServerPort);
        try
        {
            var oldServerRun = await RunObservabilityAsync("pid", oldServerPort);
            oldServerRun.Stdout.ShouldBeEmpty();
            oldServerRun.Exit.ShouldBe(ErrorCode.Server.TooOldForObservability);
            oldServerRun.Stderr.ShouldContain("does not expose /observability");
        }
        finally
        {
            await oldServer.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    ///     The verb answers without touching the bank it was pointed at: the data root holds no
    ///     bank, and the run leaves none behind. This is the promise the reference documents
    ///     ("the verb never opens the bank, resolves the encryption key, or loads the embedding
    ///     engine") and nothing else pinned it.
    /// </summary>
    [RetryFact]
    public async Task LiveServer_AnswersWithoutOpeningTheBank()
    {
        await using var env = await AcquireCleanEnvAsync();
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        var host = McpServerSetup.CreateServerHost(Config(port));
        lease.ReleaseForBind();
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var ownRoot = TestData.CreateTempRoot("ai-raccoon-observability-own-bank");
            var bank = SqliteConnectionFactory.BankPathFor(
                new InfrastructureOptions { DataRoot = ownRoot, Scope = InstallScope.User });
            File.Exists(bank).ShouldBeFalse();

            var run = await RunObservabilityAsync("counters", port, ownRoot);

            run.Exit.ShouldBe(ErrorCode.Ok.Success);
            run.Stdout.ShouldBe($"{MonitoringCommandRenderer.RenderCounters(Environment.ProcessId)}{Environment.NewLine}");
            File.Exists(bank).ShouldBeFalse("the verb must not open, create or migrate the bank");
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private ServerConfig Config(int port) => new(port, McpTransport.Http, new InfrastructureOptions { DataRoot = _dataRoot, Scope = InstallScope.User }, TimeSpan.Zero);

    /// <summary>Ctrl-C is not "nothing listening": it propagates, and the dispatcher exits 130.</summary>
    [RetryFact]
    public async Task CallerCancellation_Propagates_InsteadOfReportingNoServer()
    {
        using var lease = LoopbackPort.Reserve();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        CliArgs.TryParse(["serve", "observability", "pid", "--port", lease.Port.ToString()], out var parsed);

        await Should.ThrowAsync<OperationCanceledException>(() => TestData.CreateObservabilityRunner()
            .RunAsync(parsed!, new StandardStreams(TextReader.Null, TextWriter.Null, TextWriter.Null), cts.Token));
    }

    private static async Task<ObservabilityRun> RunObservabilityAsync(string kind, int port, string? dataRoot = null)
    {
        var argv = dataRoot is null
            ? new[] { "serve", "observability", kind, "--port", port.ToString() }
            : new[] { "--data-root", dataRoot, "serve", "observability", kind, "--port", port.ToString() };
        CliArgs.TryParse(argv, out var parsed);
        parsed!.Errors.ShouldBeEmpty();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await TestData.CreateObservabilityRunner().RunAsync(parsed, new StandardStreams(TextReader.Null, stdout, stderr), TestContext.Current.CancellationToken);
        return new ObservabilityRun(exit, stdout.ToString(), stderr.ToString());
    }

    /// <summary>A stand-in for an ai-raccoon build without the observability endpoint: a real HTTP
    /// listener with no /observability route mapped, so GET /observability naturally 404s.</summary>
    private static async Task<WebApplication> StartOldServerWithoutObservabilityAsync(int port)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        app.MapGet("/mcp", () => Results.Ok());
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }


    private static ValueTask<EnvScope> AcquireCleanEnvAsync() =>
        EnvScope.AcquireAsync(TestContext.Current.CancellationToken, (EndpointVar, null), (ProtocolVar, null),
            (EnvEncryptionKeyProvider.EnvVarName, null));

    // ── Helpers ──

    private sealed record ObservabilityRun(int Exit, string Stdout, string Stderr);

}
