using System.Text.Json;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     The schema rules every tool on <c>tools/list</c> keeps: a declared output schema, a type on
///     every output property, a description on every property, no nullable member in a required
///     list, closed value sets as enums, and an input schema that refuses unknown arguments.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ToolSchemaContractTests : IAsyncLifetime
{
    private readonly string _dataRoot = TestData.CreateTempRoot("tool-schema-contract-tests");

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

    [Fact]
    public void EveryTool_DeclaresAnOutputSchema() => Tools().Where(t => t.ProtocolTool.OutputSchema is null).Select(t => t.ProtocolTool.Name).ShouldBeEmpty();

    [Fact]
    public void EveryOutputProperty_HasAType() => Violations(tool => tool.ProtocolTool.OutputSchema, UntypedProperties).ShouldBeEmpty();

    [Fact]
    public void EveryProperty_HasADescription()
    {
        Violations(tool => tool.ProtocolTool.InputSchema, UndescribedProperties).ShouldBeEmpty();
        var missing = Violations(tool => tool.ProtocolTool.OutputSchema, UndescribedProperties);
        Console.WriteLine(string.Join(Environment.NewLine, missing.Take(120)));
        missing.ShouldBeEmpty();
    }

    [Fact]
    public void NoNullableMember_IsRequired()
    {
        Violations(tool => tool.ProtocolTool.InputSchema, RequiredNullables).ShouldBeEmpty();
        Violations(tool => tool.ProtocolTool.OutputSchema, RequiredNullables).ShouldBeEmpty();
    }

    [Fact]
    public void EveryInputSchema_RefusesAdditionalProperties() =>
        Tools()
            .Where(t => !t.ProtocolTool.InputSchema.TryGetProperty("additionalProperties", out var additional)
                        || additional.ValueKind != JsonValueKind.False)
            .Select(t => t.ProtocolTool.Name)
            .ShouldBeEmpty();

    public static TheoryData<string, string, string[]> ClosedSets() =>
        new()
        {
            { "query", "scope", ["all", "project", "shared"] },
            { "query", "docScoreFormula", ["max", "sum"] },
            { "query", "candidateWindow", ["max3x100", "max5x50"] },
            { "get_entry", "entryType", ["memory", "file", "code"] },
            { "trigger_maintenance", "action", ["memory_cleanup", "memory_sharing", "cloud_sync"] },
            { "trigger_maintenance", "mode", ["propose", "promote"] },
            { "get_statistics", "section", ["store", "engine", "quality"] },
            { "get_decision", "direction", ["upstream", "downstream", "both"] }
        };

    [Theory]
    [MemberData(nameof(ClosedSets))]
    public void ClosedValueSets_AreEnums(string tool, string parameter, string[] values)
    {
        var schema = Tools().Single(t => t.ProtocolTool.Name == tool).ProtocolTool.InputSchema;
        var property = schema.GetProperty("properties").GetProperty(parameter);

        property.TryGetProperty("enum", out var declared).ShouldBeTrue($"{tool}.{parameter} declares no enum");
        declared.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString())
            .ShouldBe(values, ignoreOrder: true);
    }

    private List<string> Violations(Func<McpServerTool, JsonElement?> schemaOf, Func<string, JsonElement, IEnumerable<string>> rule) =>
    [
        .. Tools().SelectMany(tool => schemaOf(tool) is { } schema
            ? rule(tool.ProtocolTool.Name, schema)
            : [])
    ];

    /// <summary>Each property schema reachable from <paramref name="schema" />, with its dotted path.</summary>
    private static IEnumerable<SchemaNode> Properties(string path, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (schema.TryGetProperty("properties", out var properties))
        {
            foreach (var property in properties.EnumerateObject())
            {
                var childPath = $"{path}.{property.Name}";
                yield return new SchemaNode(childPath, property.Value);
                foreach (var nested in Properties(childPath, property.Value))
                {
                    yield return nested;
                }
            }
        }

        foreach (var keyword in new[] { "items", "additionalProperties" })
        {
            if (schema.TryGetProperty(keyword, out var child))
            {
                foreach (var nested in Properties($"{path}[{keyword}]", child))
                {
                    yield return nested;
                }
            }
        }

        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (schema.TryGetProperty(keyword, out var branches))
            {
                var index = 0;
                foreach (var branch in branches.EnumerateArray())
                {
                    foreach (var nested in Properties($"{path}[{keyword}{index++}]", branch))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    /// <summary>Every object schema reachable from <paramref name="schema" />, the root included.</summary>
    private static IEnumerable<SchemaNode> Objects(string path, JsonElement schema) =>
        new[] { new SchemaNode(path, schema) }.Concat(Properties(path, schema)).Concat(Items(path, schema))
            .Where(s => s.Schema.ValueKind == JsonValueKind.Object && s.Schema.TryGetProperty("properties", out _))
            .DistinctBy(s => s.Path);

    private static IEnumerable<SchemaNode> Items(string path, JsonElement schema) =>
        Properties(path, schema).Concat([new SchemaNode(path, schema)])
            .SelectMany(s => s.Schema.ValueKind == JsonValueKind.Object && s.Schema.TryGetProperty("items", out var items)
                ? new[] { new SchemaNode($"{s.Path}[items]", items) }
                : []);

    private static IEnumerable<string> UntypedProperties(string tool, JsonElement schema) => Properties(tool, schema).Where(p => !IsTyped(p.Schema)).Select(p => p.Path);

    private static bool IsTyped(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (schema.TryGetProperty("$ref", out _) || schema.TryGetProperty("enum", out _))
        {
            return true;
        }

        if (!schema.TryGetProperty("type", out var type))
        {
            return false;
        }

        var types = type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(t => t.GetString()).ToHashSet()
            : [type.GetString()];
        if (types.Contains("object"))
        {
            return schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _);
        }

        if (types.Contains("array"))
        {
            return schema.TryGetProperty("items", out var items) && IsTyped(items);
        }

        return true;
    }

    private static IEnumerable<string> UndescribedProperties(string tool, JsonElement schema) =>
        Properties(tool, schema)
            .Where(p => p.Schema.ValueKind == JsonValueKind.Object
                        && !p.Path.EndsWith(']')
                        && (!p.Schema.TryGetProperty("description", out var description)
                            || string.IsNullOrWhiteSpace(description.GetString())))
            .Select(p => p.Path);

    private static IEnumerable<string> RequiredNullables(string tool, JsonElement schema) =>
        Objects(tool, schema).SelectMany(o =>
        {
            if (!o.Schema.TryGetProperty("required", out var required))
            {
                return [];
            }

            var properties = o.Schema.GetProperty("properties");
            return required.EnumerateArray()
                .Select(r => r.GetString()!)
                .Where(name => properties.TryGetProperty(name, out var property) && IsNullable(property))
                .Select(name => $"{o.Path}.{name}");
        });

    private static bool IsNullable(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("type", out var type)
        && (type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => t.GetString() == "null")
            : type.GetString() == "null");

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

    private readonly record struct SchemaNode(string Path, JsonElement Schema);
}
