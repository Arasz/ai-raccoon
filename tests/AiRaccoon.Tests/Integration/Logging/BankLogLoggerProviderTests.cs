using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Metrics;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Observability;
using AiRaccoon.Setup;
using AiRaccoon.Setup.Logging;
using AiRaccoon.Tests.Integration.Setup;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tests.Unit.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using Shouldly;
using xRetry.v3;
using Xunit;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     BankLogLoggerProvider's gate, all of it ADR-0156 (c) and (e): Warning and above only, the
///     exception's stack and type kept whole, <c>app_version</c> parsed from the assembly's
///     informational version and the trace/span ids read from <see cref="Activity.Current" /> at log
///     time. The quiet-host test pins the registration order: <c>QuietLogging.Configure</c> calls
///     <c>ClearProviders()</c>, so a provider registered before it is silently discarded.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(QuietLoggingCollection.Name)]
public sealed class BankLogLoggerProviderTests : IAsyncLifetime
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly List<string> _dataRoots = [];

    private bool _holdsEnvGate;

    /// <summary>
    ///     Takes <see cref="TestData.EnvVarGate" /> as a READER (docs/adr/0066): the quiet-host test below
    ///     stands up the real DI graph, which registers <c>EnvEncryptionKeyProvider</c>, so this class reads
    ///     the process-global AIRACCOON_DB_PASSPHRASE whether it means to or not. A writer mutating it mid-run
    ///     turns that read into SQLite error 26, "file is not a database".
    /// </summary>
    public async ValueTask InitializeAsync()
    {
        await TestData.EnvVarGate.WaitAsync(TestContext.Current.CancellationToken);
        _holdsEnvGate = true;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var root in _dataRoots)
        {
            TestData.DeleteTempRoot(root);
        }

        if (_holdsEnvGate)
        {
            _holdsEnvGate = false;
            TestData.EnvVarGate.Release();
        }

        return ValueTask.CompletedTask;
    }

    [RetryFact]
    public void Log_InsideAToolCall_CarriesTheBankProjectId()
    {
        var buffer = new LogBuffer(16);
        var logger = NewProvider(buffer).CreateLogger("AiRaccoon.Tools.MemoryTools");

        using (new ToolExecutionActivity(new ToolCallMetrics(SharedTraceContext.Current), "query", "alias-of-acme",
                   bankProjectId: "acme"))
        {
            using var child = new Activity("child").Start();
            logger.LogWarning("inside a tool call");
        }

        buffer.DrainUpTo(10).ShouldHaveSingleItem().ProjectId.ShouldBe("[\"acme\"]",
            "'logs dump --project-id' filters on the id the bank stores, not on what the caller typed");
    }

    [RetryFact]
    public async Task Log_ThroughMultiProjectToolCall_StoresEncodedMembers()
    {
        var buffer = new LogBuffer(16);
        using var provider = NewProvider(buffer);
        var logger = provider.CreateLogger("AiRaccoon.Tools.MemoryTools");
        var arguments = new Dictionary<string, JsonElement>
        {
            ["projectIds"] = JsonSerializer.SerializeToElement(new[] { "a,b", "c" })
        };

        await ToolTelemetry.RecordAsync(new ToolCallMetrics(SharedTraceContext.Current), "trigger_memory_sharing", arguments,
            _ =>
            {
                logger.LogWarning("multi-project call");
                return ValueTask.FromResult(new CallToolResult());
            }, CancellationToken.None);

        buffer.DrainUpTo(10).ShouldHaveSingleItem().ProjectId.ShouldBe("[\"a,b\",\"c\"]");
    }

    [RetryFact]
    public async Task Log_ThroughScalarToolCall_EncodesJsonLikeIdAsOneMember()
    {
        const string id = "[\"a\",\"b\"]";
        var buffer = new LogBuffer(16);
        using var provider = NewProvider(buffer);
        var logger = provider.CreateLogger("AiRaccoon.Tools.MemoryTools");
        var arguments = new Dictionary<string, JsonElement>
        {
            ["projectId"] = JsonSerializer.SerializeToElement(id)
        };

        await ToolTelemetry.RecordAsync(new ToolCallMetrics(SharedTraceContext.Current), "query", arguments,
            _ =>
            {
                logger.LogWarning("json-like scalar call");
                return ValueTask.FromResult(new CallToolResult());
            }, CancellationToken.None);

        buffer.DrainUpTo(10).ShouldHaveSingleItem().ProjectId.ShouldBe(JsonSerializer.Serialize(new[] { id }));
    }

    [RetryTheory]
    [InlineData("query")]
    [InlineData("trigger_memory_sharing")]
    public async Task Log_ThroughToolCallWithoutProject_HasNoProjectId(string toolName)
    {
        var buffer = new LogBuffer(16);
        using var provider = NewProvider(buffer);
        var logger = provider.CreateLogger("AiRaccoon.Tools.MemoryTools");

        await ToolTelemetry.RecordAsync(new ToolCallMetrics(SharedTraceContext.Current), toolName, null,
            _ =>
            {
                logger.LogWarning("no project");
                return ValueTask.FromResult(new CallToolResult());
            }, CancellationToken.None);

        buffer.DrainUpTo(10).ShouldHaveSingleItem().ProjectId.ShouldBeNull();
    }

    private static BankLogLoggerProvider NewProvider(ILogBuffer buffer, LogLevelFloor? floor = null) =>
        new(buffer, floor ?? new LogLevelFloor(), new AssemblyBuildStamp(typeof(BankLogLoggerProvider).Assembly),
            new FakeTimeProvider(FixedNow));

    [RetryFact]
    public void InformationIsNotStored()
    {
        var buffer = new LogBuffer(LogConfigKeys.DefaultBufferCapacity);
        // An operator who lowers the bank's own floor cannot make Information representable: the
        // column refuses it, so the provider refuses it whatever the floor says.
        var floor = new LogLevelFloor { Level = LogLevel.Trace };
        using var provider = NewProvider(buffer, floor);
        var logger = provider.CreateLogger("Test.Category");

        logger.IsEnabled(LogLevel.Information).ShouldBeFalse(
            "Information is unrepresentable in the bank sink: the column refuses it and the provider never offers it");
        logger.IsEnabled(LogLevel.Warning).ShouldBeTrue();

        logger.LogInformation("information-filler");
        logger.LogWarning("warning-marker");

        var entries = buffer.DrainUpTo(10);
        entries.ShouldHaveSingleItem("only the Warning reached the pump");
        entries[0].Level.ShouldBe("Warning");
        entries[0].Message.ShouldBe("warning-marker");
        buffer.EnqueuedCount.ShouldBe(1);
    }

    [RetryFact]
    public void StackAndVersionOnAnExceptionEntry()
    {
        var buffer = new LogBuffer(LogConfigKeys.DefaultBufferCapacity);
        using var provider = NewProvider(buffer);
        var logger = provider.CreateLogger("Test.Category");

        using var activity = new Activity("bank-log-provider-test")
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();
        activity.TraceId.ToHexString().Length.ShouldBe(32);

        var exception = CaptureFromADeepFrame();
        logger.LogError(exception, "the tool failed");

        var entry = buffer.DrainUpTo(10).ShouldHaveSingleItem();

        entry.ExceptionType.ShouldBe(typeof(InvalidOperationException).FullName);
        entry.ExceptionText.ShouldNotBeNull();
        entry.ExceptionText.ShouldContain("   at ", Case.Sensitive);
        entry.ExceptionText.ShouldContain("deep-frame-boom");

        entry.AppVersion.ShouldNotBeNullOrWhiteSpace();
        var informationalVersion = typeof(BankLogLoggerProvider).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;
        entry.AppVersion.ShouldBe(BuildStamp.Parse(informationalVersion, null).Version,
            "app_version is the parse of AssemblyInformationalVersion, never a hardcoded string");

        entry.TraceId.ShouldBe(activity.TraceId.ToHexString(),
            "the trace id is read from Activity.Current at log time, not at flush time");
        entry.SpanId.ShouldBe(activity.SpanId.ToHexString());
    }

    [RetryFact]
    public void WithoutAnAmbientActivity_TraceIdsAreNull()
    {
        var previous = Activity.Current;
        try
        {
            Activity.Current = null;
            var buffer = new LogBuffer(LogConfigKeys.DefaultBufferCapacity);
            using var provider = NewProvider(buffer);
            provider.CreateLogger("Test.Category").LogWarning("no ambient activity");

            var entry = buffer.DrainUpTo(10).ShouldHaveSingleItem();
            entry.TraceId.ShouldBeNull("a log line outside any activity is a real case, not an error");
            entry.SpanId.ShouldBeNull();
            entry.ProjectId.ShouldBeNull();
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>
    ///     The trap ADR-0156 (c) names: quiet mode's <c>ClearProviders()</c> removes every provider
    ///     registered before it, and quiet mode is the host shape that matters — a bank sink that
    ///     only works on a loud host fails exactly where the errors are.
    /// </summary>
    [RetryFact]
    public void ErrorFromAQuietHost_ReachesTheBank()
    {
        var root = TestData.CreateTempRoot("ai-raccoon-bank-log-quiet");
        _dataRoots.Add(root);
        var options = new InfrastructureOptions { DataRoot = root, Scope = InstallScope.User, Quiet = true };
        var config = new ServerConfig(DefaultOptions.Port, McpTransport.Http, options);

        using var host = McpServerSetup.CreateServerHost(config);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("quiet-bank-log-test");

        logger.LogInformation("quiet-bank-information-marker");
        logger.LogWarning("quiet-bank-warning-marker");

        var buffer = host.Services.GetRequiredService<ILogBuffer>();
        var entries = buffer.DrainUpTo(10);
        entries.ShouldHaveSingleItem(
            "exactly the Warning reached the bank sink; Information is refused and the provider survived ClearProviders()");
        entries[0].Level.ShouldBe("Warning");
        entries[0].Message.ShouldBe("quiet-bank-warning-marker");
    }

    /// <summary>
    ///     ADR-0156 (d): the loss report must not travel through the sink it reports on. The bank
    ///     provider used to be registered for every category, so the Warning a failed pass logs about
    ///     itself was re-enqueued into the pump that same pass had just drained — the pump never
    ///     emptied, the store was retried forever, and the dump was seeded with flush-failure rows.
    ///     The control line at the end proves the provider still works outside the sink's own
    ///     namespace, so this cannot pass by the sink having stopped taking anything.
    /// </summary>
    [RetryFact]
    public async Task AFailedFlush_AddsNoEntryToThePump()
    {
        var root = TestData.CreateTempRoot("ai-raccoon-bank-log-self-category");
        _dataRoots.Add(root);
        var options = new InfrastructureOptions { DataRoot = root, Scope = InstallScope.User, Quiet = true };
        var config = new ServerConfig(DefaultOptions.Port, McpTransport.Http, options);

        using var host = McpServerSetup.CreateServerHost(config);
        var pump = host.Services.GetRequiredService<ILogBuffer>();
        var flusher = new LogFlusher(pump, new FailingLogStore(), new InMemorySettings(), new LogLevelFloor(),
            TimeProvider.System, TestTelemetry.None, NoOpMeasurementRecorder.Instance,
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<LogFlusher>())
        {
            StandardError = TextWriter.Null
        };

        pump.TryEnqueue(new LogEntry(FixedNow, "Error", 900, "Test.Category", "the failure under test"))
            .ShouldBeTrue();

        await flusher.FlushOnceAsync(TestContext.Current.CancellationToken);

        pump.EnqueuedCount.ShouldBe(1,
            "the failed pass logs EventId 985 through the real logger factory; the sink must not take its own loss report back");

        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Test.OutsideTheSink")
            .LogWarning("a line outside the sink's namespace");
        pump.EnqueuedCount.ShouldBe(2,
            "the provider must still take every other category: this is a category exclusion, not a dead provider");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [RetryTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWarning_ReachesTheBankBuffer_WhateverLogLevelTheOperatorNamed(bool quiet)
    {
        var root = TestData.CreateTempRoot("ai-raccoon-bank-log-level");
        _dataRoots.Add(root);
        var options = new InfrastructureOptions
        {
            DataRoot = root, Scope = InstallScope.User, Quiet = quiet, LogLevel = LogLevel.None
        };

        using var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options));
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Test.OutsideTheSink")
            .LogWarning("a warning the operator silenced on the console");

        host.Services.GetRequiredService<ILogBuffer>().QueuedCount.ShouldBe(1,
            "--log-level governs the console or quiet file; the bank sink's floor is logs.minimum-level.global");
    }

    /// <summary>Hosted services stop in reverse registration order, so "registered first" is "stops last".</summary>
    [RetryFact]
    public void TheSinksAreRegisteredFirst_SoTheyStopAfterEveryServiceThatMayStillLog()
    {
        var root = TestData.CreateTempRoot("ai-raccoon-bank-log-order");
        _dataRoots.Add(root);
        var options = new InfrastructureOptions { DataRoot = root, Scope = InstallScope.User, Quiet = true };

        using var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options));
        var order = host.Services.GetServices<IHostedService>().Select(service => service.GetType()).ToList();

        order.Take(2).ShouldBe([typeof(MetricsFlusher), typeof(LogFlusher)],
            "the log sink drains last but one, and the metrics sink after it so the sink's loss count is still saved");
    }

    private static Exception CaptureFromADeepFrame()
    {
        try
        {
            throw new InvalidOperationException("deep-frame-boom");
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }
    }

    /// <summary>Available, but every write fails — the pass that logs EventId 985.</summary>
    private sealed class FailingLogStore : ILogStore
    {
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<long> GetOrCreateSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);

        public Task<LogSaveResult> SaveBatchAsync(IReadOnlyList<LogEntry> entries,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("writer boom");
    }
}
