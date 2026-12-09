using AiRaccoon.Hosting.Common;
using AiRaccoon.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     The prose budget and shape of <c>tools/list</c>: every tool states why to call it, how to
///     call it, and what it effects, in one short paragraph. An agent pays for every character on
///     every turn, so a description earns its place or loses it.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class McpToolDescriptionContractTests : IAsyncLifetime
{
    /// <summary>
    ///     One tool description: three labelled clauses, one paragraph. The base is doubled for a
    ///     tool whose parameter list is long: an argument it cannot explain in the schema costs a call.
    /// </summary>
    private const int ToolDescriptionBaseBudget = 240;

    /// <summary>Extra description budget per declared parameter.</summary>
    private const int ToolDescriptionBudgetPerParameter = 30;

    /// <summary>All 29 tool descriptions together — a ratchet: lower it when the surface shrinks.</summary>
    private const int ToolDescriptionTotalBudget = 7_500;

    /// <summary>One parameter description.</summary>
    private const int ParameterDescriptionBudget = 400;

    /// <summary>Every parameter description together — a ratchet: lower it when the surface shrinks.</summary>
    private const int ParameterDescriptionTotalBudget = 10_000;

    private readonly string _dataRoot = TestData.CreateTempRoot("tool-description-contract-tests");

    private IAsyncDisposable? _envGate;

    private List<McpServerTool>? _tools;

    public async ValueTask InitializeAsync() => _envGate = await TestData.HoldEnvGateAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        TestData.DeleteTempRoot(_dataRoot);
        if (_envGate is not null)
        {
            await _envGate.DisposeAsync();
        }
    }

    /// <summary>
    ///     Why (purpose and when to use it), How (the non-obvious rule), Effect (what it changes and
    ///     returns) — the three questions an agent asks before spending a call, in that order, none
    ///     of them empty.
    /// </summary>
    [Fact]
    public void EveryToolDescription_StatesWhyHowAndEffect()
    {
        var missing = Tools()
            .Select(tool => (tool.ProtocolTool.Name, Problem: ClauseProblem(Description(tool))))
            .Where(tool => tool.Problem is not null)
            .Select(tool => $"{tool.Name}: {tool.Problem}")
            .ToList();

        missing.ShouldBeEmpty();
    }

    /// <summary>The clause that is missing, out of order or empty, or null when all three are sound.</summary>
    private static string? ClauseProblem(string text)
    {
        const string why = "Why: ";
        const string how = " How: ";
        const string effect = " Effect: ";

        var whyAt = text.IndexOf(why, StringComparison.Ordinal);
        var howAt = text.IndexOf(how, StringComparison.Ordinal);
        var effectAt = text.IndexOf(effect, StringComparison.Ordinal);

        if (whyAt != 0)
        {
            return $"does not open with '{why.Trim()}' (the description is: {text})";
        }

        if (howAt < why.Length)
        {
            return $"no '{how.Trim()}' clause after '{why.Trim()}' (the description is: {text})";
        }

        if (effectAt < howAt + how.Length)
        {
            return $"no '{effect.Trim()}' clause after '{how.Trim()}' (the description is: {text})";
        }

        if (string.IsNullOrWhiteSpace(text[why.Length..howAt]))
        {
            return "the 'Why' clause is empty";
        }

        if (string.IsNullOrWhiteSpace(text[(howAt + how.Length)..effectAt]))
        {
            return "the 'How' clause is empty";
        }

        return string.IsNullOrWhiteSpace(text[(effectAt + effect.Length)..]) ? "the 'Effect' clause is empty" : null;
    }

    /// <summary>
    ///     Every value an enum offers is a call an agent can make, so the prose must account for it:
    ///     as a value the tool accepts, or as one a sibling tool owns.
    /// </summary>
    [Fact]
    public void EverySchemaEnumValue_IsAccountedForInItsDescription() =>
        Tools()
            .SelectMany(tool => DeclaredParameters(tool)
                .SelectMany(parameter => EnumValues(parameter).Select(value =>
                    (parameter.Name, Value: value, Text: $"{Description(tool)} {ParameterDescription(parameter)}")))
                .Where(declared => !Worded(declared.Text).Contains(Worded(declared.Value), StringComparison.Ordinal))
                .Select(declared => $"{tool.ProtocolTool.Name}.{declared.Name}: enum value '{declared.Value}' is not named in the description"))
            .ShouldBeEmpty();

    [Fact]
    public void EveryToolDescription_FitsItsBudget() =>
        Tools()
            .Select(tool => (tool.ProtocolTool.Name, Description: Description(tool), Budget: BudgetFor(tool)))
            .Where(tool => tool.Description.Length > tool.Budget)
            .Select(tool => $"{tool.Name} ({tool.Description.Length} chars, budget {tool.Budget})")
            .ShouldBeEmpty();

    [Fact]
    public void AllToolDescriptions_FitTheTotalBudget()
    {
        var total = Tools().Sum(tool => Description(tool).Length);
        total.ShouldBeLessThanOrEqualTo(ToolDescriptionTotalBudget, $"tools/list declares {total} characters of tool description");
    }

    [Fact]
    public void EveryParameterDescription_FitsItsBudget() =>
        Parameters()
            .Where(parameter => parameter.Description.Length > ParameterDescriptionBudget)
            .Select(parameter => $"{parameter.Tool}.{parameter.Name} ({parameter.Description.Length} chars)")
            .ShouldBeEmpty();

    [Fact]
    public void AllParameterDescriptions_FitTheTotalBudget()
    {
        var total = Parameters().Sum(parameter => parameter.Description.Length);
        total.ShouldBeLessThanOrEqualTo(ParameterDescriptionTotalBudget, $"tools/list declares {total} characters of parameter description");
    }

    private static string Description(McpServerTool tool) => tool.ProtocolTool.Description ?? string.Empty;

    private static string ParameterDescription(System.Text.Json.JsonProperty parameter) =>
        parameter.Value.TryGetProperty("description", out var description) ? description.GetString() ?? string.Empty : string.Empty;

    /// <summary>The values an enum property offers; empty for a property that is not an enum.</summary>
    private static IEnumerable<string> EnumValues(System.Text.Json.JsonProperty parameter) =>
        parameter.Value.TryGetProperty("enum", out var values) && values.ValueKind == System.Text.Json.JsonValueKind.Array
            ? values.EnumerateArray().Where(value => value.ValueKind == System.Text.Json.JsonValueKind.String).Select(value => value.GetString()!)
            : [];

    /// <summary>Lower-case letters only, so `depends_on` and `dependsOn` compare equal.</summary>
    private static string Worded(string text) => string.Concat(text.Where(char.IsLetter)).ToLowerInvariant();

    private static int BudgetFor(McpServerTool tool) =>
        ToolDescriptionBaseBudget + ToolDescriptionBudgetPerParameter * DeclaredParameters(tool).Count();

    private static IEnumerable<System.Text.Json.JsonProperty> DeclaredParameters(McpServerTool tool) =>
        tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var properties)
        && properties.ValueKind == System.Text.Json.JsonValueKind.Object
            ? properties.EnumerateObject()
            : [];

    private IEnumerable<(string Tool, string Name, string Description)> Parameters() =>
        Tools().SelectMany(tool =>
            DeclaredParameters(tool)
                .Where(property => property.Value.TryGetProperty("description", out _))
                .Select(property => (tool.ProtocolTool.Name, property.Name, property.Value.GetProperty("description").GetString() ?? string.Empty)));

    private List<McpServerTool> Tools()
    {
        if (_tools is not null)
        {
            return _tools;
        }

        var host = McpServerSetup.CreateServerHost(
            new ServerConfig(0, McpTransport.Http, TestData.CreateInfrastructureOptions(_dataRoot)));
        var options = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        _tools =
        [
            .. (options.ToolCollection ?? throw new InvalidOperationException("no tools registered"))
            .OrderBy(t => t.ProtocolTool.Name, StringComparer.Ordinal)
        ];
        return _tools;
    }
}
