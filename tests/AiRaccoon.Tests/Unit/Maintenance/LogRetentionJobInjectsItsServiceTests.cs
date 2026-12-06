using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Maintenance;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Setup;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Maintenance;

/// <summary>
///     The reaper resolves the one <see cref="LogRetentionService" /> the container holds, the same
///     way `logs prune` does, instead of constructing a private copy inside its pass. A job that news
///     its own collaborator cannot be given a different one, and the two retention paths then differ
///     silently while every behavioural test stays green.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogRetentionJobInjectsItsServiceTests : IDisposable
{
    private readonly string _dataRoot = TestData.CreateTempRoot("log-retention-inject");

    [Fact]
    public void LogRetentionJob_TakesTheContainersService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.RegisterMemoryServices(new InfrastructureOptions { DataRoot = _dataRoot, Scope = InstallScope.User });
        using var provider = services.BuildServiceProvider();

        var job = provider.GetRequiredService<IReadOnlyList<IMaintenanceJob>>()
            .OfType<LogRetentionJob>()
            .ShouldHaveSingleItem();
        var service = (LogRetentionService)provider.GetRequiredService<ILogRetentionService>();

        job.Retention.ShouldBeSameAs(service,
            "the reaper must use the registered instance, not a constructor call inside RunAsync");
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);
}
