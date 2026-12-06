using System.Text.Json;
using AiRaccoon.Core.Memory;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Setup;
using AiRaccoon.Tests.Integration.Setup;
using AiRaccoon.Tests.TestHelpers;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NSubstitute;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     Runs the call-tool filters in the order the host registers them, then reads the stored log
///     rows: a line the outer refusal filter writes must carry the call's project ids.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
[Collection(QuietLoggingCollection.Name)]
public sealed class RefusalLogProjectIdTests : IAsyncLifetime
{
    private readonly string _dataRoot = TestData.CreateTempRoot("ai-raccoon-refusal-project-id");

    private IAsyncDisposable? _envGate;

    public async ValueTask InitializeAsync() =>
        _envGate = await TestData.HoldEnvGateAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        TestData.DeleteTempRoot(_dataRoot);
        if (_envGate is not null)
        {
            await _envGate.DisposeAsync();
        }
    }

    [RetryFact]
    public async Task ARefusalOrFailureRow_CarriesTheProjectIdsOfItsCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new InfrastructureOptions { DataRoot = _dataRoot, Scope = InstallScope.User, Quiet = true };
        await TestData.SeedBankAsync(options, ct);
        using var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options));

        await CallAsync(host.Services, "get_entry", """{"projectId":"proj-refused"}""",
            new UnknownHashException("deadbeef", "proj-refused"), ct);
        await CallAsync(host.Services, "add_memory", """{"projectId":"proj-failed"}""",
            new InvalidOperationException("boom"), ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await CallAsync(host.Services, "query", """{"projectId":"proj-timed-out","query":"q"}""",
            new OperationCanceledException(cancelled.Token), cancelled.Token);
        await CallAsync(host.Services, "trigger_memory_sharing", """{"projectIds":["proj-a","proj-b"]}""",
            new InvalidOperationException("boom"), ct);

        await ActivatorUtilities.CreateInstance<LogFlusher>(host.Services).FlushOnceAsync(ct);
        await using var connection = await host.Services.GetRequiredService<ISqliteConnectionFactory>().OpenBankAsync(ct);
        var projects = (await connection.QueryAsync<string?>(new CommandDefinition(
            "SELECT project_id FROM log_entries WHERE category = 'AiRaccoon.Tools.ToolRefusals' ORDER BY id",
            cancellationToken: ct))).ToList();

        projects.ShouldBe(
        [
            """["proj-refused"]""",
            """["proj-failed"]""",
            """["proj-timed-out"]""",
            """["proj-a","proj-b"]"""
        ]);
    }

    private static async Task CallAsync(IServiceProvider services, string tool, string arguments, Exception failure,
        CancellationToken ct)
    {
        var filters = services.GetRequiredService<IOptions<McpServerOptions>>().Value.Filters.Request.CallToolFilters;
        McpRequestHandler<CallToolRequestParams, CallToolResult> handler =
            (_, _) => ValueTask.FromException<CallToolResult>(failure);
        for (var i = filters.Count - 1; i >= 0; i--)
        {
            handler = filters[i](handler);
        }

        var context = new RequestContext<CallToolRequestParams>(Substitute.For<McpServer>(),
            new JsonRpcRequest { Method = "tools/call", Id = new RequestId("refusal-project-id") },
            new CallToolRequestParams
            {
                Name = tool,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)
            })
        {
            Services = services
        };

        (await handler(context, ct)).IsError.ShouldBe(true);
    }
}
