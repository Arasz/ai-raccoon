using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Layering;

/// <summary>
///     ADR-0159: the command users type comes from the build (<c>ToolName.Command</c>). The literal
///     <c>ai-raccoon</c> may stay in src only where it is a kept contract, listed below with a reason.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class PublicNameAllowlistTests
{
    private const string Literal = "ai-raccoon";

    private sealed record Allowed(string File, string Pattern, string Reason);

    private static readonly Allowed[] Allowlist =
    [
        new("*", "ai-raccoon: ", "internal diagnostic and exception prefix"),
        new("*", ".ai-raccoon", "data directory name"),
        new("*", "ai-raccoon.ignore", "user-repository ignore file name"),
        new("*", "ai-raccoon.manifest.json", "embedding model manifest file name"),
        new("src/AiRaccoon/Observability/ServerInfo.cs", "ServerName = \"ai-raccoon\"", "server identity; serve --restart tells its own server from a foreign one"),
        new("src/AiRaccoon/Hosting/Node/ObservabilityRunner.cs", "ServerName = \"ai-raccoon\"", "observability name matched against ServerInfo.ServerName"),
        new("src/AiRaccoon/Observability/OtlpExportState.cs", "DefaultServiceName = \"ai-raccoon\"", "OTLP service and meter name"),
        new("src/AiRaccoon/Hosting/Common/IdentityProof.cs", "ai-raccoon/identity/v1", "identity proof domain label"),
        new("src/AiRaccoon/Hosting/Common/IdentityProof.cs", "an older ai-raccoon build, a non-ai-raccoon listener", "diagnostic naming the server identity"),
        new("src/AiRaccoon/Hosting/Node/ServerRestart.cs", "the ai-raccoon {Version}", "log naming the server identity it found"),
        new("src/AiRaccoon/Hosting/Node/ServerRestart.cs", "an ai-raccoon server", "log naming the server identity it looked for"),
        new("src/AiRaccoon.Core/Encryption/SshKeyDerivation.cs", "ai-raccoon-db-key/v1", "key-derivation label; changing it makes encrypted banks unreadable"),
        new("src/AiRaccoon.Infrastructure/Sqlite/Encryption/KeyCheckSidecar.cs", "ai-raccoon-keycheck/v1", "key-check domain label"),
        new("src/AiRaccoon.Infrastructure/Sync/SyncBlobAuthenticator.cs", "ai-raccoon-sync-auth", "sync blob authentication key info"),
        new("src/AiRaccoon/Hosting/Proxy/BackendSessions.cs", "ai-raccoon-backend", "internal MCP client name the proxy presents to its backend"),
        new("src/AiRaccoon.Infrastructure/Embedding/OnnxEmbeddingGenerator.cs", "GetTempPath(), \"ai-raccoon\"", "temp directory name"),
        new("src/AiRaccoon.Infrastructure/Embedding/OrtSessionLog.cs", "EnvironmentLogId = \"ai-raccoon\"", "ONNX runtime log id"),
        new("src/AiRaccoon.Infrastructure/Embedding/EntryEmbedder.cs", "ai-raccoon embedding engine probe", "engine probe text; changing it changes probe vectors"),
        new("src/AiRaccoon/Setup/LegacyNameNotice.cs", "LegacyCommand = \"ai-raccoon\"", "the legacy command name the move notice recognises"),
        new("src/AiRaccoon/Setup/Cli/Render/McpEntryRenderer.cs", "\"ai-raccoon\":{", "MCP server entry key; renaming changes users' tool permission ids"),
    ];

    [Fact]
    public void Literal_AppearsInSourceOnlyWhereAllowlisted()
    {
        var root = RepositoryRoot();
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            var lineNumber = 0;
            foreach (var line in File.ReadLines(path))
            {
                lineNumber++;
                if (IsComment(line) || !line.Contains(Literal, StringComparison.Ordinal))
                {
                    continue;
                }

                var remainder = line;
                foreach (var entry in Allowlist.Where(e => e.File == "*" || e.File == relative))
                {
                    remainder = remainder.Replace(entry.Pattern, string.Empty, StringComparison.Ordinal);
                }

                if (remainder.Contains(Literal, StringComparison.Ordinal))
                {
                    offenders.Add($"{relative}:{lineNumber}: {line.Trim()}");
                }
            }
        }

        offenders.ShouldBeEmpty("ADR-0159: build the command from ToolName.Command, or allowlist a kept contract with a reason.");
    }

    [Fact]
    public void EveryAllowlistEntry_MatchesSomething()
    {
        var root = RepositoryRoot();
        foreach (var entry in Allowlist)
        {
            entry.Reason.ShouldNotBeNullOrWhiteSpace();
            var files = entry.File == "*"
                ? Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                : [Path.Combine(root, entry.File)];
            files.Any(f => File.Exists(f) && File.ReadAllText(f).Contains(entry.Pattern, StringComparison.Ordinal))
                .ShouldBeTrue($"allowlist entry '{entry.File}' / '{entry.Pattern}' matches nothing; delete it");
        }
    }

    private static bool IsComment(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AiRaccoon.slnx")))
        {
            dir = dir.Parent;
        }

        dir.ShouldNotBeNull("AiRaccoon.slnx not found above the test binary");
        return dir.FullName;
    }
}
