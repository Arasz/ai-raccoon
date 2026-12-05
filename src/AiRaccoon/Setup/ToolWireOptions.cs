using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace AiRaccoon.Setup;

/// <summary>
///     Serializer options for tools without an output schema: the SDK defaults, with null members
///     omitted from the wire (ADR-0088).
/// </summary>
internal static class ToolWireOptions
{
    internal static JsonSerializerOptions Value { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.MakeReadOnly();
        return options;
    }
}
