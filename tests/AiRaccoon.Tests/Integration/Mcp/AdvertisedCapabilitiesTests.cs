using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiRaccoon.Tests.TestHelpers;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Mcp;

/// <summary>
///     The capability object the <c>initialize</c> result advertises is a contract with every client:
///     exactly logging, prompts and tools, each empty because this server has a fixed tool/prompt list
///     and sends no <c>notifications/*/list_changed</c>. Nothing else pins it — the proxy test compares
///     the proxy's capabilities to the backend's, so a change to the set moves both sides and stays green.
///     This reads the raw loopback bytes whatever the transport does to them.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class AdvertisedCapabilitiesTests
{
    /// <summary>The revision the client saw, and the one the assertions name: it is the youngest
    /// version reachable through the initialize handshake.</summary>
    private const string ProtocolVersion = "2025-11-25";

    /// <summary>
    ///     Clause order is deliberate: presence first, so a lost registration reddens a name.
    /// </summary>
    [RetryFact]
    public async Task Initialize_AdvertisesExactlyLoggingPromptsAndTools_EachEmpty()
    {
        var dataRoot = TestData.CreateTempRoot("advertised-capabilities");
        try
        {
            await using var server = await RealMcpServerFixture.StartAsync(dataRoot, TestContext.Current.CancellationToken);
            var capabilities = await AdvertisedCapabilitiesAsync(server, TestContext.Current.CancellationToken);
            var advertised = capabilities.ToJsonString();

            // (1) Presence: the two registrations this server makes, plus the capability the SDK
            // always advertises. Said before the set equality so a missing name names the name.
            capabilities.ContainsKey("logging").ShouldBeTrue(
                $"logging is always advertised by the SDK; a {ProtocolVersion} initialize carried {advertised}");
            capabilities.ContainsKey("tools").ShouldBeTrue(
                $"WithTools registers a fixed tool list; a {ProtocolVersion} initialize carried {advertised}");
            capabilities.ContainsKey("prompts").ShouldBeTrue(
                $"WithPrompts<MemoryPrompts> registers a prompt list; a {ProtocolVersion} initialize carried {advertised}");

            // (2) The exact key set, order-insensitive: the advertised set is the implemented set.
            capabilities.Select(member => member.Key).Order(StringComparer.Ordinal).ToList()
                .ShouldBe(
                    ["logging", "prompts", "tools"],
                    $"a {ProtocolVersion} initialize must advertise exactly logging, prompts and tools; "
                    + $"a capability with nothing behind it is a promise the server breaks. Carried: {advertised}");

            // (3) The two spec members that would redden (2) as an extra key, named here so the
            // failure says which promise was invented rather than only that the set differs.
            capabilities.ContainsKey("resources").ShouldBeFalse(
                $"no resource is registered, so resources must be absent; a {ProtocolVersion} initialize carried {advertised}");
            capabilities.ContainsKey("completions").ShouldBeFalse(
                $"no completion handler is registered, so completions must be absent; a {ProtocolVersion} initialize carried {advertised}");

            // (4) logging has no members in the schema, so it is exactly {}.
            var logging = capabilities["logging"].ShouldNotBeNull(
                $"a {ProtocolVersion} initialize must carry a logging object; carried {advertised}");
            logging.GetValueKind().ShouldBe(JsonValueKind.Object,
                $"logging must be a JSON object; a {ProtocolVersion} initialize carried {logging.ToJsonString()}");
            logging.AsObject().Count.ShouldBe(0,
                $"logging takes no parameters in {ProtocolVersion}, so it must be exactly {{}}; carried {logging.ToJsonString()}");

            // (5) tools and prompts carry nothing but listChanged, and listChanged is false or absent —
            // {} and {{"listChanged":false}} state the same contract, so neither form is forbidden.
            foreach (var name in (string[])["tools", "prompts"])
            {
                var capability = capabilities[name].ShouldNotBeNull(
                    $"a {ProtocolVersion} initialize must carry a {name} object; carried {advertised}");
                capability.GetValueKind().ShouldBe(JsonValueKind.Object,
                    $"{name} must be a JSON object; a {ProtocolVersion} initialize carried {capability.ToJsonString()}");

                var members = capability.AsObject();
                members.Select(member => member.Key).Order(StringComparer.Ordinal).ToList()
                    .ShouldBeSubsetOf(["listChanged"],
                        $"{name} has no member but listChanged in {ProtocolVersion}; carried {capability.ToJsonString()}");

                if (members.TryGetPropertyValue("listChanged", out var listChanged))
                {
                    // GetValueKind() pins the value and its type in one assertion: JsonValueKind.False
                    // is the `false` literal, so a string "false" or a 0 cannot pass it.
                    listChanged.ShouldNotBeNull(
                        $"{name}.listChanged must be false when present, not null; carried {capability.ToJsonString()}");
                    listChanged.GetValueKind().ShouldBe(JsonValueKind.False,
                        $"{name}.listChanged must be false or absent: the list is fixed at startup and no "
                        + $"notifications/{name}/list_changed is ever sent. Carried {capability.ToJsonString()}");
                }
            }
        }
        finally
        {
            TestData.DeleteTempRoot(dataRoot);
        }
    }

    /// <summary>
    ///     Posts a raw initialize and returns the capabilities object from the wire. A raw POST, not
    ///     McpClient: production sets <c>Stateless = true</c>, and the SDK rewrites the advertised
    ///     capabilities on a stateless transport, so the wire is the only place the client's view is
    ///     visible. Test hosts carry no McpToken, so no credential is sent.
    /// </summary>
    private static async Task<JsonObject> AdvertisedCapabilitiesAsync(RealMcpServerFixture server, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = server.BaseUri };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");

        // Built as JSON, not pasted: the requested revision has one source in this file.
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "capability-contract", ["version"] = "1" }
            }
        }.ToJsonString();
        using var response = await http.PostAsync("mcp",
            new StringContent(body, Encoding.UTF8, "application/json"), cancellationToken);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        // Streamable HTTP answers a POST either as one JSON document or as SSE frames whose data:
        // lines carry the message; take the first frame regardless of which the server chose.
        var payload = raw.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal)) is { } frame
            ? frame["data:".Length..].Trim()
            : raw;

        var envelope = JsonNode.Parse(payload).ShouldNotBeNull(
            $"a {ProtocolVersion} initialize must answer with a JSON-RPC envelope; the wire carried: {raw}");
        envelope["result"].ShouldNotBeNull(
            $"a {ProtocolVersion} initialize must succeed; the wire carried: {raw}");
        return envelope["result"]!["capabilities"].ShouldNotBeNull(
                $"a {ProtocolVersion} initialize result must carry a capabilities object; the wire carried: {raw}")
            .AsObject();
    }
}
