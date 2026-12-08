using AiRaccoon.Hosting.Common;
using AiRaccoon.Hosting.Proxy;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Settings;
using AiRaccoon.Setup;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

/// <summary>
///     The CLI's half of attach-or-start with the identity proof (ADR-0106): every settings-routed
///     verb attaches to a <em>proven</em> listener on <see cref="ServerConfig.Port" />, starts one
///     on the configured port after confirmed refusal, and refuses unproven listeners without spawning. Exercised against fake probe/verifier/launcher seams,
///     so the acquire/token/wrap logic is pinned without a real process spawn and without depending
///     on how the test host itself was launched.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class CliSettingsBackendTests
{
    /// <summary>A packaged apphost: what Environment.ProcessPath names for an installed ai-raccoon.</summary>
    private const string AppHost = "/opt/ai-raccoon/ai-raccoon";

    /// <summary>The dotnet muxer: what Environment.ProcessPath names under `dotnet exec`/`dotnet run`.</summary>
    private const string DotnetHost = "/usr/local/share/dotnet/dotnet";

    private static ServerConfig Config(int port, string dataRoot) =>
        new(port, McpTransport.Http, new InfrastructureOptions { DataRoot = dataRoot, Scope = InstallScope.User });

    [Fact]
    public async Task AcquireAsync_WithAProvenListener_AttachesWithoutSpawning()
    {
        var dataRoot = TestData.CreateTempRoot("cli-settings-proven");
        try
        {
            await TestData.SeedBankAsync(TestData.CreateInfrastructureOptions(dataRoot), TestContext.Current.CancellationToken);
            await new McpTokenFile(dataRoot).EnsureAsync(TestContext.Current.CancellationToken);
            var launcher = new ThrowingBackendLauncher();
            var prover = new FakeIdentityProver();
            var logger = new FakeLogger();
            var disclosure = new RecordingDisclosure();

            var store = await CliSettingsBackend.AcquireAsync(launcher, prover, new FakeServerProbe(ProbeVerdict.Answered),
                AppHost, Config(54221, dataRoot), logger, disclosure, TestContext.Current.CancellationToken);

            store.ShouldBeOfType<ServerSettingsStore>();
            prover.Calls[0].ShouldBe(new Uri("http://127.0.0.1:54221/mcp"));
            // ADR-0156 amendment 2026-12-08: a disclosure is console output, not a log record, so no
            // console floor can hide it — it reaches the disclosure channel whatever the level is.
            disclosure.Lines.Count.ShouldBe(1);
            var line = disclosure.Lines[0];
            line.ShouldContain("54221");
            line.ShouldContain("serve --restart --port 54221");
            line.ShouldNotContain("--attach");
            logger.Collector.GetSnapshot().ShouldNotContain(
                r => r.Message.Contains("keeps running after this command exits"));
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WithNoListener_StartsOnTheConfiguredPort()
    {
        var dataRoot = TestData.CreateTempRoot("cli-settings-cold-port");
        try
        {
            await TestData.SeedBankAsync(TestData.CreateInfrastructureOptions(dataRoot), TestContext.Current.CancellationToken);
            await new McpTokenFile(dataRoot).EnsureAsync(TestContext.Current.CancellationToken);
            var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:54222/mcp", null));

            var store = await CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(),
                new FakeServerProbe(ProbeVerdict.NotListening), AppHost, Config(54222, dataRoot),
                new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken);

            store.ShouldBeOfType<ServerSettingsStore>();
            launcher.AcquireCalls.ShouldBe(1);

        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheListenerCannotProve_RefusesWithoutStarting()
    {
        var dataRoot = TestData.CreateTempRoot("cli-settings-fallback-unproven");
        try
        {
            await TestData.SeedBankAsync(TestData.CreateInfrastructureOptions(dataRoot), TestContext.Current.CancellationToken);
            await new McpTokenFile(dataRoot).EnsureAsync(TestContext.Current.CancellationToken);
            var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:54225/mcp", null));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(IdentityProofFailure.BadSignature),
                    new FakeServerProbe(ProbeVerdict.Answered), AppHost, Config(54226, dataRoot),
                    new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain("54226");
            error.Code.ShouldBe(ErrorCode.Server.Unproven);
            launcher.AcquireCalls.ShouldBe(0);
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenThePortIsOutOfRange_RefusesItAsUndialable_WithoutCallingTheLauncher()
    {
        var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:0/mcp", null));

        var error = await Should.ThrowAsync<UndialablePortException>(() =>
            CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.Answered),
                AppHost, Config(0, "/tmp/unused"), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

        error.Message.ShouldContain("--port 0");
        launcher.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task AcquireAsync_WhenTheBankIsMissing_RefusesNoBank_HoweverTheProcessWasLaunched()
    {
        var dataRoot = TestData.CreateTempRoot("cli-settings-backend-no-bank");
        try
        {
            foreach (var processPath in new[] { AppHost, DotnetHost, null })
            {
                var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:54222/mcp", null));

                await Should.ThrowAsync<BankMissingException>(() =>
                    CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.Answered),
                        processPath, Config(54222, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

                launcher.Calls.ShouldBe(0);
            }
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheProcessIsTheDotnetHost_ThrowsUnavailable_WithoutCallingTheLauncher()
    {
        var dataRoot = await TestData.CreateTempRootWithBankAsync("cli-settings-backend-dotnet-host", TestContext.Current.CancellationToken);
        try
        {
            var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:54220/mcp", null));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.Answered),
                    DotnetHost, Config(54220, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain("dotnet host");
            error.Code.ShouldBe(ErrorCode.Reach.AutoStartUnsupported);
            error.Message.ShouldContain("serve --port 54220");
            launcher.Calls.ShouldBe(0);
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheProcessPathIsUnknown_ThrowsUnavailable_WithoutCallingTheLauncher()
    {
        var dataRoot = await TestData.CreateTempRootWithBankAsync("cli-settings-backend-unknown-path", TestContext.Current.CancellationToken);
        try
        {
            var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:54221/mcp", null));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.Answered),
                    null, Config(54221, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain("unknown");
            error.Code.ShouldBe(ErrorCode.Reach.AutoStartUnsupported);
            launcher.Calls.ShouldBe(0);
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheLauncherFindsNoUrl_ThrowsUnavailable_NamingThePort()
    {
        var dataRoot = await TestData.CreateTempRootWithBankAsync("cli-settings-backend-no-url", TestContext.Current.CancellationToken);
        try
        {
            var launcher = new FakeBackendLauncher(new BackendResult(null, 3));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.NotListening),
                    AppHost, Config(54217, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain("54217");
            error.Code.ShouldBe(ErrorCode.Reach.Unavailable);
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheLauncherFindsNoUrl_ButCapturedStderr_IncludesItInTheMessage()
    {
        var dataRoot = await TestData.CreateTempRootWithBankAsync("cli-settings-backend-stderr", TestContext.Current.CancellationToken);
        try
        {
            var launcher = new FakeBackendLauncher(new BackendResult(null, 3, "ai-raccoon: could not decrypt the bank"));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.NotListening),
                    AppHost, Config(54219, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain("could not decrypt the bank");
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheLauncherThrowsBackendStart_WrapsAsUnavailable()
    {
        var dataRoot = await TestData.CreateTempRootWithBankAsync("cli-settings-backend-start-throws", TestContext.Current.CancellationToken);
        try
        {
            var launcher = new FakeBackendLauncher(new BackendStartException("could not start it", new InvalidOperationException()));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.NotListening),
                    AppHost, Config(54218, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain("could not start it");
            error.Code.ShouldBe(ErrorCode.Reach.StartFailed);
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    [Fact]
    public async Task AcquireAsync_WhenTheDataRootHoldsNoToken_ThrowsUnavailable_NamingTheTokenPath()
    {
        var dataRoot = TestData.CreateTempRoot("cli-settings-backend-no-token");
        try
        {
            // The bank must exist (F39) while the token deliberately does not — that absence is
            // the verdict this test pins. The listener proves, so the acquire itself succeeds.
            await TestData.SeedBankAsync(TestData.CreateInfrastructureOptions(dataRoot), TestContext.Current.CancellationToken);
            var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:1/mcp", null));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.Answered),
                    AppHost, Config(1, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Message.ShouldContain(McpTokenFile.FileName);
            launcher.Calls.ShouldBe(0);
            File.Exists(new McpTokenFile(dataRoot).Path).ShouldBeFalse();
            error.Code.ShouldBe(ErrorCode.Server.NoToken);
            // ADR-0107 PC.4: identity is already proven (FakeIdentityProver defaults to proven) by
            // the time the token is read, so "another data root" is never a live possibility here.
            error.Message.ShouldNotContain("another data root");
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    /// <summary>
    ///     ADR-0107 PC.4: <see cref="McpTokenFile.RefusalReason" /> (set by <see cref="McpTokenFile.Read" />
    ///     when the state directory is not owner-only) is the real, actionable cause — it must be
    ///     surfaced instead of the generic "holds no token" line.
    /// </summary>
    [Fact]
    public async Task AcquireAsync_WhenTheStateDirectoryIsNotOwnerOnly_SurfacesTheRefusalReason()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("UnixFileMode is POSIX-only");
            return;
        }

        var dataRoot = TestData.CreateTempRoot("cli-settings-backend-not-owner-only");
        try
        {
            await TestData.SeedBankAsync(TestData.CreateInfrastructureOptions(dataRoot), TestContext.Current.CancellationToken);
            File.SetUnixFileMode(dataRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
            var launcher = new FakeBackendLauncher(new BackendResult("http://127.0.0.1:1/mcp", null));

            var error = await Should.ThrowAsync<SettingsServerUnavailableException>(() =>
                CliSettingsBackend.AcquireAsync(launcher, new FakeIdentityProver(), new FakeServerProbe(ProbeVerdict.Answered),
                    AppHost, Config(1, dataRoot), new FakeLogger(), new RecordingDisclosure(), TestContext.Current.CancellationToken));

            error.Code.ShouldBe(ErrorCode.Server.NoToken);
            error.Message.ShouldContain("chmod 700");
        }
        finally
        {
            File.SetUnixFileMode(dataRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    /// <summary>Records what the command disclosed: a line owed to the operator, not a log record.</summary>
    private sealed class RecordingDisclosure : IDisclosureOutput
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string line) => Lines.Add(line);
    }

    private sealed class FakeBackendLauncher : IBackendLauncher
    {
        private readonly Exception? _throws;
        private readonly BackendResult _result;

        public FakeBackendLauncher(BackendResult result) => _result = result;
        public FakeBackendLauncher(Exception throws) => _throws = throws;

        public int Calls { get; private set; }

        public int AcquireCalls { get; private set; }

        public string? FileName { get; private set; }

        public Task<BackendResult> AcquireAsync(int port, string fileName, IReadOnlyList<string> arguments, CancellationToken ctx)
        {
            Calls++;
            AcquireCalls++;
            FileName = fileName;
            return _throws is null ? Task.FromResult(_result) : Task.FromException<BackendResult>(_throws);
        }
    }

    /// <summary>Any launcher call is a gate failure: the proven path must never consult it.</summary>
    private sealed class ThrowingBackendLauncher : IBackendLauncher
    {

        public Task<BackendResult> AcquireAsync(int port, string fileName, IReadOnlyList<string> arguments, CancellationToken ctx) =>
            throw new InvalidOperationException("a proven listener must be attached to, never start anything");
    }
}
