using AiRaccoon.Core.Memory;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite.Encryption.Providers;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Tests.TestHelpers;
using Shouldly;
using xRetry.v3;
using Xunit;

namespace AiRaccoon.Tests.Integration.Setup;

/// <summary>
///     AppRunner: the one-shot config-verb path shares the server's bank resolution
///     (--data-root/--install-scope) and wires the real bank, watch store, and encryption resolver.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class CliCommandRunnerTests : IDisposable
{
    private readonly string _dataRoot = TestData.CreateTempRoot("ai-raccoon-config-verb-runner");

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    private async Task<(int Exit, string Out, string Err, ServerConfig Config)> Run(string[] args, bool expectParseErrors = false)
    {
        CliArgs.TryParse(args, out var parsed);
        if (!expectParseErrors)
        {
            parsed!.Errors.ShouldBeEmpty();
        }

        var config = parsed!.Options.ToServerConfig();

        // Serialized with the encryption tests: AIRACCOON_DB_PASSPHRASE is process-global and
        // must be cleared during a run so a dev machine's value cannot poison a fresh-bank test.
        // The Console redirect stays inside the gate: a prior holder's restore must not run
        // between our SetOut and the AppRunner's stream capture.
        await using var env = await EnvScope.AcquireAsync(TestContext.Current.CancellationToken,
            (EnvEncryptionKeyProvider.EnvVarName, null));

        // WP7 (ADR-0075 §5.3): every command but the write opt-out list (encryption, model set) is
        // bound to a server-backed ISettingsStore now. This class is about scope/exit-code plumbing,
        // not the transport, so it supplies a fast fake instead of a real server — the transport
        // itself is pinned by ServerSettingsStoreTests/CliContractTests/CliBankWriteTests.
        var exit = 0;
        var (stdout, stderr) = await ConsoleCapture.RunAsync(async () =>
            exit = await new AppRunner((_, _, _) => Task.FromResult<ISettingsStore>(new InMemorySettings())).Run(args));
        return (exit, stdout, stderr, config);
    }

    [RetryFact]
    public async Task AccessDefaultShow_ReturnsConfigCommandsExitCode()
    {
        var (exit, stdout, _, _) = await Run(["--data-root", _dataRoot, "settings", "security", "access", "default", "list"]);

        exit.ShouldBe(0);
        stdout.ShouldContain("rw");
    }

    [RetryFact]
    public async Task VerbError_ReturnsInvalidArgument_NotTheEncryptionKeyExitCode()
    {
        var (exit, _, stderr, _) = await Run(["--data-root", _dataRoot, "settings", "security", "access", "default", "set", "bogus"]);

        exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        exit.ShouldNotBe(ErrorCode.Key.Unresolved);
        stderr.ShouldContain("invalid access mode");
    }

    /// <summary>
    ///     Scope/path resolution, not the settings transport: `settings ...` no longer opens the bank
    ///     from the CLI process (ADR-0075 §5.3), so this uses `encryption show` — the write opt-out,
    ///     still bank-backed directly (EncryptionCommands.ShowAsync opens it to answer) — as the probe.
    /// </summary>
    [RetryFact]
    public async Task UserScope_WritesBankUnderDataRoot()
    {
        var (exit, _, _, config) = await Run(["--data-root", _dataRoot, "encryption", "list"]);

        exit.ShouldBe(0);
        config.Options.Scope.ShouldBe(InstallScope.User);
        File.Exists(Path.Combine(_dataRoot, "memory.db")).ShouldBeTrue();
    }

    [RetryFact]
    public async Task ProjectScope_WritesBankUnderDotAiRaccoon()
    {
        var (exit, _, _, config) = await Run(
            ["--data-root", _dataRoot, "--install-scope", "project", "encryption", "list"]);

        exit.ShouldBe(0);
        config.Options.Scope.ShouldBe(InstallScope.Project);
        File.Exists(Path.Combine(_dataRoot, ".ai-raccoon", "memory.db")).ShouldBeTrue();
    }

    /// <summary>UX-F4: a missing required argument must be reported once — not once from
    /// System.CommandLine's own error rendering, once from CliRendering's own loop, and once
    /// more from ConfigCommands reformatting the exception thrown when it dispatches anyway.</summary>
    [RetryFact]
    public async Task MissingArgument_PrintsTheErrorExactlyOnce()
    {
        var (exit, _, stderr, _) = await Run(["--data-root", _dataRoot, "settings", "security", "access", "set"], expectParseErrors: true);

        exit.ShouldBe(ErrorCode.Usage.MissingValue);
        CountOccurrences(stderr, "Required argument 'project-id|*' missing for command: 'set'.").ShouldBe(1);
        CountOccurrences(stderr, "Required argument 'ro|rw|full' missing for command: 'set'.").ShouldBe(1);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        for (var index = haystack.IndexOf(needle, StringComparison.Ordinal);
             index >= 0;
             index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [RetryFact]
    public async Task WatchRegistered_WiresWatchStoreFromBank()
    {
        var (exit, stdout, _, _) = await Run(["--data-root", _dataRoot, "watch", "registered"]);

        exit.ShouldBe(0);
        stdout.ShouldContain("no registered watches");
    }

    [RetryFact]
    public async Task EncryptionShow_ResolvesKeyThroughSidecar()
    {
        var (exit, stdout, _, _) = await Run(["--data-root", _dataRoot, "encryption", "list"]);

        exit.ShouldBe(0);
        stdout.ShouldContain("source: env");
    }

    /// <summary>QA-1: --version must exit after rendering, not fall through to the proxy
    /// (which attaches to, or spawns, a server on the machine).</summary>
    [RetryFact]
    public async Task Version_ExitsWithoutLaunchingTheProxy()
    {
        var (exit, stdout, stderr, _) = await Run(["--version"]);

        exit.ShouldBe(0);
        stdout.ShouldBeEmpty();
        stderr.ShouldMatch(@"^\d+\.\d+\.\d+");
    }

    /// <summary>QA-5: encryption unset on an env-keyed bank with no passphrase must take the
    /// documented warning path; the DI-composed command must not hand the Bitwarden provider
    /// an env-source EncryptionData (Guard: "encryptionData.SecretId must not be null").</summary>
    [RetryFact]
    public async Task EncryptionUnset_EnvKeyedBankNoPassphrase_WarnsAndExitsNoEnvPassphrase()
    {
        // Create the bank first: on a missing bank, unset takes the clean-reset path (exit 0).
        // `encryption show` opens the bank directly (ADR-0075 §5.3 opt-out); a `settings ...` verb
        // no longer would, so it cannot seed this precondition any more.
        var (seedExit, _, _, _) = await Run(["--data-root", _dataRoot, "encryption", "list"]);
        seedExit.ShouldBe(0);

        var (exit, _, stderr, _) = await Run(["--data-root", _dataRoot, "encryption", "unset"]);

        exit.ShouldBe(ErrorCode.Key.NoEnvPassphrase);
        stderr.ShouldContain("no AIRACCOON_DB_PASSPHRASE set");
        stderr.ShouldNotContain("must not be null");
    }

    /// <summary>QA-1: verb-level --help must exit 0 after rendering; it must not run the
    /// dispatcher on the bare verb path (which errored "unhandled command: sync").</summary>
    [RetryFact]
    public async Task VerbHelp_ExitsZero_WithoutRunningTheVerb()
    {
        var (exit, _, stderr, _) = await Run(["settings", "sync", "--help"]);

        exit.ShouldBe(0);
        stderr.ShouldNotContain("unhandled command");
    }
}
