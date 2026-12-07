using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AiRaccoon.Setup;

/// <summary>
///     The schema contract every tool declares (ADR-0163): a nullable member is optional, so an
///     omitted null validates, and an input schema refuses properties it does not declare.
/// </summary>
internal static class ToolSchemas
{
    /// <summary>Rewrites the tool's input and output schemas in place to the contract.</summary>
    internal static void Apply(McpServerTool tool)
    {
        var protocol = tool.ProtocolTool;
        protocol.InputSchema = Normalize(protocol.InputSchema, refuseUnknown: true);
        if (protocol.OutputSchema is { } output)
        {
            protocol.OutputSchema = Normalize(output, refuseUnknown: false);
        }
    }

    /// <summary>The argument names the tool's input schema declares.</summary>
    private static IReadOnlySet<string> DeclaredArguments(Tool tool) =>
        tool.InputSchema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal)
            : [with(StringComparer.Ordinal)];

    /// <summary>
    ///     The CallToolFilter that refuses an argument the called tool does not declare, instead of
    ///     letting the SDK drop it. An unknown tool passes through to the unknown-tool guidance.
    /// </summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> UnknownArgumentFilter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, cancellationToken) =>
        {
            if (request is { Params: { Arguments: { } arguments } call, MatchedPrimitive: McpServerTool tool }
                && DeclaredArguments(tool.ProtocolTool) is var declared
                && arguments.Keys.FirstOrDefault(name => !declared.Contains(name)) is { } unknown)
            {
                throw new ArgumentException(
                    $"{call.Name} does not take '{unknown}'; its arguments are {string.Join(", ", declared.Order(StringComparer.Ordinal))}.");
            }

            return next(request, cancellationToken);
        };

    private static JsonElement Normalize(JsonElement schema, bool refuseUnknown)
    {
        var node = JsonNode.Parse(schema.GetRawText())!;
        Visit(node);
        if (refuseUnknown && node is JsonObject root)
        {
            root["additionalProperties"] = false;
        }

        return JsonSerializer.SerializeToElement(node, McpJsonUtilities.DefaultOptions);
    }

    private static void Visit(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                DropNullableFromRequired(obj);
                foreach (var child in obj.Select(pair => pair.Value).ToList())
                {
                    Visit(child);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Visit(item);
                }

                break;
        }
    }

    private static void DropNullableFromRequired(JsonObject obj)
    {
        if (obj["required"] is not JsonArray required || obj["properties"] is not JsonObject properties)
        {
            return;
        }

        foreach (var name in required.Select(r => r?.GetValue<string>()).OfType<string>().ToList())
        {
            if (properties[name] is JsonObject property && IsNullable(property))
            {
                required.Remove(required.First(r => r?.GetValue<string>() == name));
            }
        }

        if (required.Count == 0)
        {
            obj.Remove("required");
        }
    }

    private static bool IsNullable(JsonObject property) =>
        property["type"] switch
        {
            JsonValue value => value.GetValue<string>() == "null",
            JsonArray types => types.Any(t => t?.GetValue<string>() == "null"),
            _ => false
        };
}
