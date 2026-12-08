using System.Runtime.InteropServices;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Setup;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Hosting.Proxy;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Settings;
using AiRaccoon.Setup;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Setup.Cli.Render;
using AiRaccoon.Setup.Logging;

namespace AiRaccoon;

public sealed class AppRunner
{
    private readonly Func<ServerConfig, ILoggerFactory, CancellationToken, Task<ISettingsStore>> _acquireServerSettingsStore;
    private readonly string _command;
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _processPath;
    private readonly StandardStreams _streams;

    public AppRunner() : this(CliSettingsBackend.AcquireAsync)
    {
    }

    /// <summary>
    ///     Test seam: substitutes the settings-server acquisition (ADR-0075 §5.1) with a fake, so a
    ///     command routed through the server never needs a real backend to answer.
    /// </summary>
    internal AppRunner(Func<ServerConfig, ILoggerFactory, CancellationToken, Task<ISettingsStore>> acquireServerSettingsStore)
        : this(acquireServerSettingsStore, Environment.ProcessPath)
    {
    }

    /// <summary>
    ///     Test seam: also fixes this process's path, so the proxy's auto-start verdict does not
    ///     depend on how the test host itself was launched (the dotnet muxer cannot be a backend).
    /// </summary>
    internal AppRunner(Func<ServerConfig, ILoggerFactory, CancellationToken, Task<ISettingsStore>> acquireServerSettingsStore, string? processPath)
        : this(acquireServerSettingsStore, processPath, new StandardStreams(Console.In, Console.Out, Console.Error), ToolName.Command)
    {
    }

    /// <summary>Test seam: also fixes the standard streams and the command name this build claims to be.</summary>
    internal AppRunner(
        Func<ServerConfig, ILoggerFactory, CancellationToken, Task<ISettingsStore>> acquireServerSettingsStore,
        string? processPath,
        StandardStreams streams,
        string command)
    {
        _acquireServerSettingsStore = acquireServerSettingsStore;
        _processPath = processPath;
        _streams = streams;
        _command = command;
    }

    internal CancellationToken Token => _cts.Token;

    /// <summary>
    ///     Test seam: counts how many times a one-shot path wired shutdown-signal cancellation —
    ///     the observable that tells a routed launch (proxy or CLI command: 1) from one that returned
    ///     early (parse failure, help/version: 0).
    /// </summary>
    internal int ShutdownCancellationRegistrations { get; private set; }

    public async Task<int> Run(string[] args)
    {
        if (LegacyNameNotice.For(_command) is { } notice)
        {
            await _streams.WriteErrorLineAsync(notice);
        }

        CliArgs.TryParse(args, out var parsed);
        var cliInput = parsed!;
        cliInput.RenderTo(_streams);
        if (cliInput.ShowHelp || cliInput.ShowVersion)
        {
            return ErrorCode.Ok.Success;
        }

        if (cliInput.Errors.Count > 0)
        {
            return cliInput.FailureCode;
        }

        if (cliInput.IsCommandInput)
        {
            return await RunCliCommand(cliInput);
        }

        // Bare launches proxy to the HTTP backend (ADR-0020, D2b): there is no in-process
        // server path anymore — the stdio plain host and the bare-http full server are deleted.
        return await RunProxy(cliInput);
    }

    /// <summary>
    ///     Wires SIGINT/SIGTERM to Token cancellation for a one-shot path (.NET-F3) — the CLI-command
    ///     and proxy paths get no host shutdown pipeline, so without this a signal just kills the
    ///     process outright instead of letting Token cancellation drive a graceful unwind.
    /// </summary>
    private IDisposable RegisterShutdownCancellation()
    {
        ShutdownCancellationRegistrations++;
        return new ShutdownSignalRegistration(
            PosixSignalRegistration.Create(PosixSignal.SIGINT, OnPosixSignal),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnPosixSignal));
    }

    /// <summary>Cancels Token instead of letting the runtime terminate the process outright.</summary>
    internal void OnPosixSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        _cts.Cancel();
    }

    private async Task<int> RunCliCommand(CliInput cliInput)
    {
        using var shutdown = RegisterShutdownCancellation();
        var services = new ServiceCollection();
        ConfigureConsoleLogging(services, cliInput.ServerConfig.Options);
        services.RegisterCoreMemoryServices(cliInput.ServerConfig.Options);
        services.RegisterCommands();

        // Write-exclusivity (ADR-0075 §5.3): every command except the declared opt-out list is
        // bound to the server-backed store instead of the direct one RegisterCoreMemoryServices
        // just registered — this overrides that registration, the same pattern
        // SettingsStoreInjectionTests uses. The opt-out list never resolves this, so it never
        // pays for a probe or an auto-start. loggerFactory's lifetime must outlast the dispatch
        // below — LazyServerSettingsStore may not call the acquire closure until then.
        ILoggerFactory? settingsLoggerFactory = null;
        if (!CliWriteOptOuts.WritesDirectly(cliInput.CommandPath))
        {
            settingsLoggerFactory = CreateCliLoggerFactory(cliInput.ServerConfig.Options);
            var loggerFactory = settingsLoggerFactory;
            services.BindCliToServer(new LazyServerSettingsStore(ctx => _acquireServerSettingsStore(cliInput.ServerConfig, loggerFactory, ctx)));
        }

        try
        {
            await using var providder = services.BuildServiceProvider();
            var configCommands = providder.GetRequiredService<ConfigCommands>();
            return await configCommands.RunAsync(cliInput, _streams, Token);
        }
        finally
        {
            settingsLoggerFactory?.Dispose();
        }
    }

    private async Task<int> RunProxy(CliInput cliInput)
    {
        using var shutdown = RegisterShutdownCancellation();
        var services = new ServiceCollection();
        // The bare launch is the long-lived MCP surface; its console keeps the Warning floor.
        ConfigureConsoleLogging(services, cliInput.ServerConfig.Options, consoleFloor: true);
        services.RegisterCoreMemoryServices(cliInput.ServerConfig.Options);
        services.RegisterProxyServices();
        await using var provider = services.BuildServiceProvider();
        var proxyRunner = provider.GetRequiredService<IProxyRunner>();
        return await proxyRunner.RunAsync(cliInput.ServerConfig, _streams, _processPath, Token);
    }

    /// <summary>
    ///     One-shot graphs get no host logging pipeline; quiet mode must still reach them
    ///     or a quiet stdio bridge prints per-request HttpClient lines to the terminal (QA-4).
    /// </summary>
    private static void ConfigureConsoleLogging(IServiceCollection services, InfrastructureOptions options, bool consoleFloor = false) =>
        services.AddLogging(builder => ConfigureCliLogging(builder, options, consoleFloor));

    /// <summary>
    ///     Standalone twin of <see cref="ConfigureConsoleLogging" />: the settings-server acquire
    ///     (ADR-0075 §5.1) needs an <see cref="ILoggerFactory" /> before the CLI-command DI graph exists.
    /// </summary>
    private static ILoggerFactory CreateCliLoggerFactory(InfrastructureOptions options) => LoggerFactory.Create(builder => ConfigureCliLogging(builder, options));

    private static void ConfigureCliLogging(ILoggingBuilder builder, InfrastructureOptions options, bool consoleFloor = false)
    {
        // A level the operator named applies to this console path too, so a loud CLI or proxy run
        // can be quietened without switching destination (ADR-0156 amendment, 2026-12-05).
        if (options.LogLevel is { } level)
        {
            builder.SetMinimumLevel(level);
        }

        // The serve host's Warning floor reaches the bare launch (the proxy), whose console showed
        // one HttpClient line per relayed request. One-shot CLI commands keep the host default: their
        // Information lines are how a command discloses the shared backend it leaves behind.
        if (consoleFloor)
        {
            HostLogging.ApplyConsoleFloor(builder, options);
        }

        if (options.Quiet)
        {
            QuietLogging.Configure(builder, options);
        }
        else
        {
            builder.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        }
    }

    private sealed class ShutdownSignalRegistration(PosixSignalRegistration first, PosixSignalRegistration second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }
}
