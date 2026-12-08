using AiRaccoon.Core.Projects;
using System.Net;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Hosting.Proxy;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Settings;
using AiRaccoon.Setup;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Logging;
using AiRaccoon.Tools;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Setup;

/// <summary>
///     Pins the owner's quiet-mode ruling as ADR-0156's 2026-12-05 amendment left it: Warning and
///     above reach the file by default, <c>--log-level</c> / <c>AIRACCOON_LOG_LEVEL</c> lower it on
///     request, nothing reaches stdout/stderr, on the sole surviving host; an unwritable log path
///     degrades to silence rather than crashing; non-quiet console behaviour is unchanged.
///     Console.Out/Error are process-global, so this class disables parallelization with itself
///     (QuietLoggingCollection) — it cannot rule out interference from unrelated tests that
///     write to Console concurrently in a different collection.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(QuietLoggingCollection.Name)]
public sealed class QuietLoggingTests : IAsyncLifetime
{
    /// <summary>A packaged apphost path for the proxy tests: the relay must reach the backend
    /// regardless of how this test host was launched (Rider runs it through the dotnet muxer).</summary>
    private const string AppHost = "/opt/ai-raccoon/ai-raccoon";

    private readonly List<string> _dataRoots = [];

    private IAsyncDisposable? _envGate;

    /// <summary>
    ///     Holds the env gate as a reader: this class opens a bank through the real host, so an
    ///     encryption test's window would make it open a plain bank with a key (docs/adr/0066).
    /// </summary>
    public async ValueTask InitializeAsync() =>
        _envGate = await TestData.HoldEnvGateAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        foreach (var root in _dataRoots)
        {
            TestData.DeleteTempRoot(root);
        }

        if (_envGate is not null)
        {
            await _envGate.DisposeAsync();
        }
    }

    /// <summary>
    ///     ADR-0106 D1: quiet mode opens its log beside the bank before `serve` mints anything, so on a
    ///     fresh project root the log is what creates the state directory. It must create it
    ///     owner-only, or the token and key mint that follows refuses the directory as shared.
    /// </summary>
    [RetryFact]
    public async Task Quiet_InAFreshProjectRoot_LeavesAStateDirectoryServeCanMintInto()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = TestData.CreateTempRoot("quiet-fresh-project");
        _dataRoots.Add(root);
        var options = TestData.CreateProjectOptions(root);

        using (new QuietFileLoggerProvider(LogFilePath(options)))
        {
        }

        File.Exists(LogFilePath(options)).ShouldBeTrue();
        File.GetUnixFileMode(Path.GetDirectoryName(LogFilePath(options))!)
            .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        (await new McpTokenFile(options).EnsureAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (await new IdentityKeyFile(options).EnsureAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    /// <summary>
    ///     Renamed off the deleted stdio host (P2 red-first rename): quiet routing is a property
    ///     of the sole host now, not of a transport shape.
    /// </summary>
    /// <remarks>
    ///     ADR-0156 amendment 2026-12-05: this test pinned the 2026-08-09 ruling "every level goes to
    ///     one file", which let an Information line reach the file. The owner amended that ruling to
    ///     "Warning by default, lowered on request", so the assertion moves with it — an amended pin
    ///     with its authority named, not a deleted one.
    /// </remarks>
    [RetryFact]
    public void Quiet_Http_NothingReachesStdoutOrStderr_ButWarningReachesTheFile()
    {
        var options = QuietOptions(InstallScope.User);
        var config = new ServerConfig(DefaultOptions.Port, McpTransport.Http, options);

        var (stdout, stderr) = ConsoleCapture.Run(() =>
        {
            using var host = McpServerSetup.CreateServerHost(config);
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("quiet-test");
            logger.LogInformation("quiet-http-info-marker");
            logger.LogWarning("quiet-http-warn-marker");
        });

        stderr.ShouldBeEmpty();
        stdout.ShouldBeEmpty();
        var fileContent = File.ReadAllText(LogFilePath(options));
        fileContent.ShouldContain("quiet-http-warn-marker");
        // ADR-0156 amendment 2026-12-05: the file's floor is Warning, so Information no longer
        // reaches it.
        fileContent.ShouldNotContain("quiet-http-info-marker");
    }

    /// <summary>
    ///     The amendment's own gate: a run that names no level keeps the file at Warning and above,
    ///     so a Debug and an Information line are absent while a Warning is present.
    /// </summary>
    [RetryFact]
    public void InformationDoesNotReachTheQuietFile_ByDefault()
    {
        var options = QuietOptions(InstallScope.Project);
        var config = new ServerConfig(DefaultOptions.Port, McpTransport.Http, options);

        var (stdout, stderr) = ConsoleCapture.Run(() =>
        {
            using var host = McpServerSetup.CreateServerHost(config);
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("quiet-default-level-test");
            logger.LogDebug("quiet-default-debug-marker");
            logger.LogInformation("quiet-default-info-marker");
            logger.LogWarning("quiet-default-warn-marker");
        });

        stdout.ShouldBeEmpty();
        stderr.ShouldBeEmpty();
        var fileContent = File.ReadAllText(LogFilePath(options));
        fileContent.ShouldContain("quiet-default-warn-marker");
        fileContent.ShouldNotContain("quiet-default-info-marker");
        fileContent.ShouldNotContain("quiet-default-debug-marker");
    }

    /// <summary>
    ///     ADR-0156 amendment: <c>--log-level</c> lowers the file's floor on request, end to end from
    ///     argv through <see cref="RootCliOptions" /> and <see cref="InfrastructureOptions" />.
    /// </summary>
    [RetryFact]
    public void LogLevel_ComesFromTheFlag()
    {
        var root = TestData.CreateTempRoot("ai-raccoon-quiet-logging");
        _dataRoots.Add(root);

        CliArgs.TryParse(
            ["--quiet", "--data-root", root, "--install-scope", "project", "--log-level", "Debug"],
            out var parsed).ShouldBeTrue();
        var options = parsed!.ServerConfig.Options;
        options.LogLevel.ShouldBe(LogLevel.Debug);

        using (var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options)))
        {
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("quiet-flag-level-test")
                .LogDebug("quiet-flag-debug-marker");
        }

        File.ReadAllText(LogFilePath(options)).ShouldContain("quiet-flag-debug-marker");
    }

    /// <summary>
    ///     An argv that names no usable level is refused before anything is built: exit 10, one stderr
    ///     line, and no log file — the run never reaches a logger. Ten, not eleven: ADR-0107 row 10 is
    ///     "a value fits its slot in the grammar but is invalid: bad enum", and row 11 is argv that does
    ///     not fit the grammar at all.
    /// </summary>
    [RetryFact]
    public async Task AnUnparseableLevel_IsAnInvalidValue()
    {
        var root = TestData.CreateTempRoot("ai-raccoon-quiet-logging");
        _dataRoots.Add(root);
        var options = new InfrastructureOptions { DataRoot = root, Scope = InstallScope.Project, Quiet = true };

        var (stdout, stderr) = await ConsoleCapture.RunAsync(async () =>
        {
            var exit = await new AppRunner(CliSettingsBackend.AcquireAsync, AppHost).Run(
                ["--quiet", "--data-root", root, "--install-scope", "project", "--log-level", "Loud"]);
            exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        });

        stdout.ShouldBeEmpty();
        var lines = stderr.Split(['\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.ShouldHaveSingleItem();
        lines[0].ShouldContain("--log-level");
        File.Exists(LogFilePath(options)).ShouldBeFalse("nothing is written when the argv names no usable level");
    }

    /// <summary>
    ///     Two levels, and they stay apart: the file's level is the flag/env/default resolved at the
    ///     pre-host boundary, the bank sink's is <c>logs.minimum-level.global</c> read per pass. A Debug
    ///     file level must not raise (nor lower) the sink above its own setting.
    /// </summary>
    [RetryFact]
    public void TheBankSinkKeepsItsOwnLevel_WhenTheFileLevelIsLower()
    {
        var options = QuietOptions(InstallScope.Project, LogLevel.Debug);
        var config = new ServerConfig(DefaultOptions.Port, McpTransport.Http, options);
        using var host = McpServerSetup.CreateServerHost(config);
        // What LogFlusher writes into the floor from logs.minimum-level.global on each pass.
        host.Services.GetRequiredService<LogLevelFloor>().Level = LogLevel.Error;
        var buffer = host.Services.GetRequiredService<ILogBuffer>();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AiRaccoon.QuietLevelProbe");

        logger.LogInformation("independence-info-marker");
        logger.LogWarning("independence-warn-marker");
        logger.LogError("independence-error-marker");

        var fileContent = File.ReadAllText(LogFilePath(options));
        fileContent.ShouldContain("independence-info-marker");
        fileContent.ShouldContain("independence-warn-marker");
        var stored = buffer.DrainUpTo(10);
        stored.ShouldHaveSingleItem("the bank sink's floor is Error: the file's Debug level does not reach it");
        stored[0].Message.ShouldBe("independence-error-marker");
    }

    // Deleted with the combined host shape (P2): D6's combined mode shared CreateWebHost with
    // plain HTTP, and now everything is plain HTTP — QuietHttp_... below (console silence plus
    // the category floors in the file) is the surviving joint assertion.

    /// <summary>Same principle as WP4's endpoint guard: an observability misconfiguration must
    /// never take the server down. A directory occupying the log file's path makes it unwritable.</summary>
    [RetryFact]
    public async Task Quiet_UnwritableLogPath_HostStillStartsAndServes()
    {
        var options = QuietOptions(InstallScope.Project);
        Directory.CreateDirectory(LogFilePath(options));

        var config = new ServerConfig(0, McpTransport.Http, options);
        using var host = McpServerSetup.CreateServerHost(config);
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await host.Services.GetRequiredService<IProjectRegistry>()
                .RegisterAsync("quiet-unwritable-probe", null, TestContext.Current.CancellationToken);
            var tools = ActivatorUtilities.CreateInstance<MemoryTools>(host.Services);
            var envelope = await tools.List("quiet-unwritable-probe", TestContext.Current.CancellationToken);

            envelope.Data.ShouldNotBeNull();
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A named Information level: the console's floor is Warning unless the operator names
    /// one (ADR-0156, 2026-12-08), so a test that wants an Information line on the console must name it.</summary>
    [RetryFact]
    public void NonQuietHost_KeepsInformation_OnConsole()
    {
        var config = new ServerConfig(DefaultOptions.Port, McpTransport.Http, LoudOptions(InstallScope.User, LogLevel.Information));

        var entries = Capture(logger => logger.LogInformation("loud-info-marker"), config);

        entries.ShouldContain(e => e.Contains("loud-info-marker", StringComparison.Ordinal));
    }

    /// <summary>Per-request ASP.NET Core chatter and the MCP request-handler INFO lines flood a
    /// non-quiet serve log; this pins the default-level fix without reaching for --quiet, which
    /// would also silence AiRaccoon's own Information logs. Run at Information, because at the
    /// amended Warning floor the app-info assertion would pass for the level's reason rather than
    /// the category floor's, which is the defect this pins.</summary>
    [RetryFact]
    public void HttpHost_QuietsAspNetCoreAndMcpServerCategories_ButKeepsAppInfo()
    {
        var config = new ServerConfig(0, McpTransport.Http, LoudOptions(InstallScope.User, LogLevel.Information));

        var entries = CaptureFactory(factory =>
        {
            var aspNetCore = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
            aspNetCore.LogInformation("aspnet-info-marker");
            aspNetCore.LogWarning("aspnet-warn-marker");

            var routing = factory.CreateLogger("Microsoft.AspNetCore.Routing.EndpointMiddleware");
            routing.LogInformation("routing-info-marker");

            var mcpServer = factory.CreateLogger("ModelContextProtocol.Server.McpServer");
            mcpServer.LogInformation("mcp-info-marker");

            var app = factory.CreateLogger("AiRaccoon.Something");
            app.LogInformation("app-info-marker");
        }, config);

        entries.ShouldNotContain(e => e.Contains("aspnet-info-marker", StringComparison.Ordinal));
        entries.ShouldContain(e => e.Contains("aspnet-warn-marker", StringComparison.Ordinal));
        entries.ShouldNotContain(e => e.Contains("routing-info-marker", StringComparison.Ordinal));
        entries.ShouldNotContain(e => e.Contains("mcp-info-marker", StringComparison.Ordinal));
        entries.ShouldContain(e => e.Contains("app-info-marker", StringComparison.Ordinal));
    }

    /// <summary>J1: HostLogging.Configure's quiet branch returned before the transport floors were
    /// applied, so a quiet HTTP serve wrote every ASP.NET Core/MCP-server INFO line to the file —
    /// destination is chosen by quiet, level policy by transport, and both must hold together.
    /// Run at Debug, because at the amended Warning default the ASP.NET assertion would pass for the
    /// level's reason rather than the category floor's, which is the defect this pins.</summary>
    [RetryFact]
    public void QuietHttp_QuietsAspNetCoreCategory_ButKeepsAppInfo_InTheFile()
    {
        var options = QuietOptions(InstallScope.Project, LogLevel.Debug);
        var config = new ServerConfig(0, McpTransport.Http, options);

        var (stdout, stderr) = ConsoleCapture.Run(() =>
        {
            using var host = McpServerSetup.CreateServerHost(config);
            var factory = host.Services.GetRequiredService<ILoggerFactory>();
            factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics").LogInformation("quiet-http-aspnet-info-marker");
            factory.CreateLogger("AiRaccoon.Something").LogInformation("quiet-http-app-info-marker");
        });

        stdout.ShouldBeEmpty();
        stderr.ShouldBeEmpty();
        var fileContent = File.ReadAllText(LogFilePath(options));
        fileContent.ShouldNotContain("quiet-http-aspnet-info-marker");
        fileContent.ShouldContain("quiet-http-app-info-marker");
    }

    /// <summary>QA-4: the proxy path builds its own container; quiet mode must reach it too. A
    /// quiet proxy bridge that relays every request must not print HttpClient info lines to the
    /// operator's terminal.</summary>
    [RetryFact]
    public async Task QuietProxy_HttpClientRelayLogs_StayOutOfStderr()
    {
        var options = QuietOptions(InstallScope.User);
        // F39: the proxy's auto-launch refuses an empty non-default root before it probes, so a
        // fixture that means to relay must hold a real bank. The fake must hold this root's identity
        // key (A11) or the acquire falls back to a private spawn and the relay under test never happens.
        await TestData.SeedBankAsync(options, TestContext.Current.CancellationToken);
        await new McpTokenFile(options.DataRoot).EnsureAsync(TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        await using var fake = await StartProvenFakeAsync(options, port);

        var (stdout, stderr) = await ConsoleCapture.RunAsync(async () =>
        {
            var exit = await new AppRunner(CliSettingsBackend.AcquireAsync, AppHost).Run(
                ["--quiet", "--data-root", options.DataRoot, "--port", port.ToString()]);
        });

        stdout.ShouldBeEmpty();
        stderr.ShouldNotContain("System.Net.Http");
    }

    /// <summary>
    ///     ADR-0156 amendment: a level named by the flag or the environment variable quiets a loud
    ///     run's console too, so the relay can be quietened without switching destination — the same
    ///     relay as the positive control below, one level deeper.
    /// </summary>
    [RetryFact]
    public async Task LoudProxy_HttpClientRelayLogs_StayOutOfStderr_WhenTheLevelIsWarning()
    {
        var options = LoudOptions(InstallScope.User);
        await TestData.SeedBankAsync(options, TestContext.Current.CancellationToken);
        await new McpTokenFile(options.DataRoot).EnsureAsync(TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        await using var fake = await StartProvenFakeAsync(options, port);

        var (stdout, stderr) = await ConsoleCapture.RunAsync(async () =>
        {
            await new AppRunner(CliSettingsBackend.AcquireAsync, AppHost).Run(
                ["--log-level", "Warning", "--data-root", options.DataRoot, "--port", port.ToString()]);
        });

        stdout.ShouldBeEmpty();
        stderr.ShouldNotContain("System.Net.Http");
    }

    /// <summary>Positive control for QA-4: without --quiet, and at the Information floor the
    /// operator names, the same relay attempt logs its HttpClient traffic to the console provider.
    /// The level is named because Warning is the console's default: an unnamed run would print no
    /// HttpClient line at all, and the control would then assert nothing about the quiet/console pair.</summary>
    [RetryFact]
    public async Task LoudProxy_HttpClientRelayLogs_ReachStderr()
    {
        var options = LoudOptions(InstallScope.User);
        await TestData.SeedBankAsync(options, TestContext.Current.CancellationToken);
        await new McpTokenFile(options.DataRoot).EnsureAsync(TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        await using var fake = await StartProvenFakeAsync(options, port);

        var (_, stderr) = await ConsoleCapture.RunAsync(async () =>
        {
            await new AppRunner(CliSettingsBackend.AcquireAsync, AppHost).Run(
                ["--log-level", "information", "--data-root", options.DataRoot, "--port", port.ToString()]);
        });

        stderr.ShouldContain("System.Net.Http");
    }

    /// <summary>A bare launch is the proxy, and its console keeps the same Warning floor as the
    /// serve host: an unnamed run prints no HttpClient relay line, where the old default printed one
    /// Information line per relayed request (four per POST: two handler stages, start and end).</summary>
    [RetryFact]
    public async Task DefaultProxy_DoesNotLogHttpClientAtInformation()
    {
        var options = LoudOptions(InstallScope.User);
        await TestData.SeedBankAsync(options, TestContext.Current.CancellationToken);
        await new McpTokenFile(options.DataRoot).EnsureAsync(TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        await using var fake = await StartProvenFakeAsync(options, port);

        var (_, stderr) = await ConsoleCapture.RunAsync(async () =>
        {
            await new AppRunner(CliSettingsBackend.AcquireAsync, AppHost).Run(
                ["--data-root", options.DataRoot, "--port", port.ToString()]);
        });

        stderr.ShouldNotContain("System.Net.Http");
    }

    /// <summary>The proxy logs through its DI graph, so that graph carries the MCP chatter floor:
    /// the relay's MCP client and stdio server INFO lines stay out, their warnings and the app's own lines do not.</summary>
    [RetryFact]
    public void ProxyServices_QuietModelContextProtocolCategory_ButKeepAppInfo()
    {
        var services = new ServiceCollection();
        var recorder = new RecorderProvider();
        services.AddLogging(builder => builder.AddProvider(recorder));
        services.RegisterProxyServices();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<ILoggerFactory>();

        factory.CreateLogger("ModelContextProtocol.Client.McpClient").LogInformation("proxy-mcp-info-marker");
        factory.CreateLogger("ModelContextProtocol.Client.McpClient").LogWarning("proxy-mcp-warn-marker");
        factory.CreateLogger("AiRaccoon.Hosting.Proxy.BackendSessions").LogInformation("proxy-app-info-marker");

        recorder.Entries.ShouldNotContain(e => e.Contains("proxy-mcp-info-marker", StringComparison.Ordinal));
        recorder.Entries.ShouldContain(e => e.Contains("proxy-mcp-warn-marker", StringComparison.Ordinal));
        recorder.Entries.ShouldContain(e => e.Contains("proxy-app-info-marker", StringComparison.Ordinal));
    }

    /// <summary>The retired fallback warning must never reappear.</summary>
    private const string FallbackWarning = "starting a private backend on an ephemeral port instead";

    /// <summary>Quiet mode keeps the actionable identity refusal on stderr.</summary>
    [RetryFact]
    public async Task QuietProxy_UnprovenListener_RefusalStaysOnStderr()
    {
        var options = QuietOptions(InstallScope.User);
        var (stdout, stderr) = await RunProxyAgainstAnUnprovenSquatterAsync(options, "--quiet");

        stdout.ShouldBeEmpty();
        stderr.ShouldNotContain(FallbackWarning);
        stderr.ShouldContain("no extra backend was started", Case.Sensitive);
        // Quiet mode opens the log file at provider construction even when nothing is written,
        // so its existence is asserted unconditionally: a missing file must fail, not skip.
        File.Exists(LogFilePath(options)).ShouldBeTrue("quiet mode always opens its log file");
        File.ReadAllText(LogFilePath(options)).ShouldNotContain(FallbackWarning);
    }

    /// <summary>The actionable refusal also reaches stderr without quiet mode.</summary>
    [RetryFact]
    public async Task LoudProxy_UnprovenListener_RefusalReachesStderr()
    {
        var options = LoudOptions(InstallScope.User);
        var (_, stderr) = await RunProxyAgainstAnUnprovenSquatterAsync(options);

        stderr.ShouldContain("no extra backend was started");
        File.Exists(LogFilePath(options)).ShouldBeFalse();
    }

    /// <summary>A listener without identity proof must be refused even when the executable is missing.</summary>
    private static async Task<(string Out, string Err)> RunProxyAgainstAnUnprovenSquatterAsync(
        InfrastructureOptions options, params string[] flags)
    {
        await TestData.SeedBankAsync(options, TestContext.Current.CancellationToken);
        await new McpTokenFile(options.DataRoot).EnsureAsync(TestContext.Current.CancellationToken);
        using var lease = LoopbackPort.Reserve();
        var port = lease.Port;
        lease.ReleaseForBind();
        await using var squatter = await FakeRaccoon.StartAsync(port, HttpStatusCode.Unauthorized,
            TestContext.Current.CancellationToken);

        return await ConsoleCapture.RunAsync(async () =>
        {
            var exit = await new AppRunner(CliSettingsBackend.AcquireAsync, AppHost).Run(
                [.. flags, "--data-root", options.DataRoot, "--port", port.ToString()]);
            exit.ShouldBe(ErrorCode.Server.Unproven);
        });
    }

    /// <summary>A FakeRaccoon that proves it serves <paramref name="options"/>'s root, so the
    /// acquire attaches instead of falling back (A11).</summary>
    private static async Task<FakeRaccoon> StartProvenFakeAsync(InfrastructureOptions options, int port)
    {
        var keyFile = new IdentityKeyFile(options);
        var signer = await keyFile.EnsureAsync(TestContext.Current.CancellationToken)
                     ?? throw new InvalidOperationException("the fixture could not mint its identity key");
        return await FakeRaccoon.StartAsync(port, HttpStatusCode.Unauthorized,
            TestContext.Current.CancellationToken,
            proof: new FakeRaccoonProof { Signer = signer, RootFp = IdentityProof.RootFingerprint(keyFile.StateDirectory) });
    }

    private InfrastructureOptions QuietOptions(InstallScope scope, LogLevel? logLevel = null) => Options(scope, quiet: true, logLevel);

    private InfrastructureOptions LoudOptions(InstallScope scope, LogLevel? logLevel = null) => Options(scope, quiet: false, logLevel);

    private InfrastructureOptions Options(InstallScope scope, bool quiet, LogLevel? logLevel = null)
    {
        var root = TestData.CreateTempRoot("ai-raccoon-quiet-logging");
        _dataRoots.Add(root);
        return new InfrastructureOptions { DataRoot = root, Scope = scope, Quiet = quiet, LogLevel = logLevel };
    }

    private static string LogFilePath(InfrastructureOptions options) => QuietLogging.LogFilePath(options);


    private static List<string> Capture(Action<ILogger> emit, ServerConfig config)
    {
        using var host = McpServerSetup.CreateServerHost(config);
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var recorder = new RecorderProvider();
        factory.AddProvider(recorder);
        emit(factory.CreateLogger("quiet-test"));
        return recorder.Entries;
    }

    private static List<string> CaptureFactory(Action<ILoggerFactory> emit, ServerConfig config)
    {
        using var host = McpServerSetup.CreateServerHost(config);
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var recorder = new RecorderProvider();
        factory.AddProvider(recorder);
        emit(factory);
        return recorder.Entries;
    }

    private sealed class RecorderProvider : ILoggerProvider
    {
        public List<string> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecorderLogger(Entries);

        public void Dispose()
        {
        }

        private sealed class RecorderLogger(List<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }
}
