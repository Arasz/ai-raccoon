using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Setup.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

/// <summary>
///     The console's floor, which ADR-0156's 2026-12-08 amendment moved from the host's own
///     Information default to Warning: a run that names no level keeps Warning, and
///     <c>--log-level</c> / <c>AIRACCOON_LOG_LEVEL</c> lowers it on request. Probes
///     <see cref="ILogger.IsEnabled" /> only — no record is emitted, so nothing reaches the console.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class HostLoggingTests
{
    /// <summary>
    ///     The category that filled a server console: the backend session client logged one
    ///     Information line per relayed request.
    /// </summary>
    private const string HttpClientCategory = "System.Net.Http.HttpClient.BackendSessionClient";

    [Fact]
    public void NoNamedLevel_KeepsTheConsoleAtWarning()
    {
        var options = new InfrastructureOptions { DataRoot = "/nonexistent/unused", Scope = InstallScope.User };

        WithLogger(options, logger =>
        {
            logger.IsEnabled(LogLevel.Information).ShouldBeFalse(
                "an unnamed level leaves the console at Warning, not the host's Information default");
            logger.IsEnabled(LogLevel.Warning).ShouldBeTrue("Warning is the console's floor");
        });
    }

    [Fact]
    public void ANamedInformationLevel_LowersTheConsoleFloor()
    {
        var options = new InfrastructureOptions { DataRoot = "/nonexistent/unused", Scope = InstallScope.User, LogLevel = LogLevel.Information };

        WithLogger(options, logger => logger.IsEnabled(LogLevel.Information).ShouldBeTrue(
            "--log-level information gives the old console behaviour back"));
    }

    [Fact]
    public void ANamedDebugLevel_LowersTheConsoleFloor()
    {
        var options = new InfrastructureOptions { DataRoot = "/nonexistent/unused", Scope = InstallScope.User, LogLevel = LogLevel.Debug };

        WithLogger(options, logger => logger.IsEnabled(LogLevel.Debug).ShouldBeTrue(
            "--log-level debug reaches the console, so the floor is the named level and not Warning"));
    }

    private static void WithLogger(InfrastructureOptions options, Action<ILogger> probe)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => HostLogging.Configure(builder, options));
        using var provider = services.BuildServiceProvider();
        probe(provider.GetRequiredService<ILoggerFactory>().CreateLogger(HttpClientCategory));
    }
}
