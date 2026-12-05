using AiRaccoon.Hosting.Common;
using AiRaccoon.Setup;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Logging;
using AiRaccoon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Setup;

/// <summary>
///     ADR-0156 amendment 2026-12-05: <c>AIRACCOON_LOG_LEVEL</c> lowers the quiet file's level when no
///     flag names one, and the flag wins over it. Kept out of <see cref="QuietLoggingTests" /> because
///     that class holds the env-var gate as a reader for its whole lifetime (it runs a host), and
///     <see cref="EnvScope" /> needs the same gate as a writer.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(QuietLoggingCollection.Name)]
public sealed class QuietLoggingEnvironmentLevelTests : IAsyncLifetime
{
    private readonly List<string> _dataRoots = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (var root in _dataRoots)
        {
            TestData.DeleteTempRoot(root);
        }

        return ValueTask.CompletedTask;
    }

    [RetryFact]
    public async Task LogLevel_FallsBackToTheEnvironmentVariable()
    {
        var root = NewRoot();
        await using var env = await EnvScope.AcquireAsync(TestContext.Current.CancellationToken,
            (LogLevelSetting.EnvironmentVariable, "Debug"));

        CliArgs.TryParse(["--quiet", "--data-root", root, "--install-scope", "project"], out var parsed).ShouldBeTrue();
        var options = parsed!.ServerConfig.Options;
        options.LogLevel.ShouldBe(LogLevel.Debug);

        using (var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options)))
        {
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("quiet-env-level-test")
                .LogDebug("quiet-env-debug-marker");
        }

        File.ReadAllText(QuietLogging.LogFilePath(options)).ShouldContain("quiet-env-debug-marker");
    }

    [RetryFact]
    public async Task FlagBeatsTheEnvironmentVariable()
    {
        var root = NewRoot();
        await using var env = await EnvScope.AcquireAsync(TestContext.Current.CancellationToken,
            (LogLevelSetting.EnvironmentVariable, "Debug"));

        CliArgs.TryParse(["--quiet", "--data-root", root, "--install-scope", "project", "--log-level", "Warning"],
            out var parsed).ShouldBeTrue();
        var options = parsed!.ServerConfig.Options;
        options.LogLevel.ShouldBe(LogLevel.Warning);

        using (var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options)))
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("quiet-env-level-test");
            logger.LogDebug("quiet-env-lost-debug-marker");
            logger.LogWarning("quiet-flag-warn-marker");
        }

        var fileContent = File.ReadAllText(QuietLogging.LogFilePath(options));
        fileContent.ShouldContain("quiet-flag-warn-marker");
        // The flag wins over the environment variable, so Debug never becomes the floor.
        fileContent.ShouldNotContain("quiet-env-lost-debug-marker");
    }

    private string NewRoot()
    {
        var root = TestData.CreateTempRoot("ai-raccoon-quiet-logging");
        _dataRoots.Add(root);
        return root;
    }
}
