using System.CommandLine;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Setup;
using AiRaccoon.Hosting.Node;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Setup.Logging;

namespace AiRaccoon.Setup.Cli;

/// <summary>
///     Defines the CLI surface: the verb families, the launch roots, and the options they
///     accept. A new settings-backed subsystem is a node under `settings` (ADR-0076), not a new
///     top-level family.
/// </summary>
internal static class CliCommandTree
{
    private const string Description = "MCP server exposing agent memory over sqlite-memory";

    /// <summary>
    ///     CLI surface is proxy|http only (stdio/https removed, P1); a hand-maintained
    ///     allowlist of the surviving pair (ADR-0104) — a new McpTransport member stays out of help
    ///     until it is added here deliberately. nameof keeps the spelling tied to the enum.
    /// </summary>
    private static readonly string TransportHelpName =
        string.Join('|', new[] { nameof(McpTransport.Proxy), nameof(McpTransport.Http) }.Select(static name => name.ToLowerInvariant()));

    /// <summary>
    ///     The root launch --port (shared with the bare launch root); serve reads it instance-based
    ///     as its fallback when serve's own --port is absent (docs/plans/2026-08-06-http-serve-mode-plan.md R7/R12).
    /// </summary>
    internal static readonly Option<int> LaunchPortOption = new("--port")
    {
        Description = "HTTP backend port, 1 to 65535; an existing listener is attached to",
        HelpName = "port",
        DefaultValueFactory = static _ => 7721
    };

    internal static readonly Option<int> ServePortOption = new("--port")
    {
        Description = "HTTP port to bind; 0 picks a random free port",
        HelpName = "port",
        DefaultValueFactory = static _ => 7721
    };

    internal static readonly Option<string> ServeIdleTimeoutOption = CreateIdleTimeoutOption();

    internal static readonly Option<bool> ServeMcpEntryOption = new("--mcp-entry")
    {
        Description = "Print the MCP client config entry for the bound URL"
    };

    /// <summary>Cycles the server already on the port instead of attaching to it (ADR-0022).</summary>
    internal static readonly Option<bool> ServeRestartOption = new("--restart")
    {
        Description = $"Stop the {ToolName.Command} server already on the port and serve in its place; a plain start when none is"
    };

    internal static readonly Option<string> ServeFormatOption = CreateFormatOption();

    /// <summary>
    ///     observability's own --port, read instance-based like ServePortOption
    ///     (docs/plans/2026-08-06-http-serve-mode-plan.md R12): unlike serve's --port, 0 is not
    ///     legal here — there is no "any free port" to dial.
    /// </summary>
    internal static readonly Option<int> ObservabilityPortOption = CreateObservabilityPortOption();

    /// <summary>The full tree: launch flags + verb commands (help rendered from this root shows the verbs).</summary>
    internal static RootCommand BuildFullRootCommand()
    {
        var root = new RootCommand(Description);
        AddLaunchOptions(root);
        root.Add(SettingsCommand());
        root.Add(ModelCommand());
        root.Add(WatchCommand());
        root.Add(ExtractCommand());
        root.Add(NoiseCommand());
        root.Add(EncryptionCommand());
        root.Add(RepairCommand());
        root.Add(ProjectCommand());
        root.Add(ServeCommand());
        root.Add(DoctorCommand());
        root.Add(LogsCommand());
        root.Add(DecisionsCommand());
        root.Add(ShareCommand());
        return root;
    }

    /// <summary>
    ///     Every subsystem's configuration, one node per subsystem (ADR-0076): a new settings-backed
    ///     subsystem is a node here, not a new top-level family nobody remembers to add. ADR-0167
    ///     caps every listed description, so the "operations live at the top level" rule costs one
    ///     clause here instead of a sentence per node.
    /// </summary>
    private static Command SettingsCommand() =>
        new("settings",
            "Runtime configuration: one node per subsystem; operations stay at the top level")
        {
            SecurityCommand(),
            SettingsModelCommand(),
            SearchCommand(),
            SyncCommand(),
            SettingsWatchCommand(),
            MaintenanceCommand(),
            MetricsCommand()
        };

    /// <summary>
    ///     Launch-only root for bare server invocations (no verb): System.CommandLine
    ///     treats a root with subcommands as requiring one, so verb-less flag sets re-parse here.
    /// </summary>
    internal static RootCommand BuildLaunchRootCommand()
    {
        var root = new RootCommand(Description);
        AddLaunchOptions(root);
        return root;
    }

    private static void AddLaunchOptions(RootCommand root)
    {
        root.Add(new Option<McpTransport>("--transport")
        {
            Description = "MCP transport; proxy relays to one HTTP backend, which is the default",
            HelpName = TransportHelpName
        });
        root.Add(new Option<string>("--data-root") { Description = "Bank data root; must precede the verb", HelpName = "path" });
        root.Add(new Option<InstallScope>("--install-scope") { Description = "Install scope; must precede the verb", HelpName = "user|project" });
        root.Add(new Option<bool>("--quiet") { Description = "Quiet mode: Warning and above go to a file beside the bank, nothing reaches stdout/stderr" });
        root.Add(new Option<string>(LogLevelSetting.OptionName)
        {
            Description = "Log level floor for the console and the quiet-mode file log; warning when unset",
            HelpName = "trace|debug|information|warning|error|critical"
        });
        root.Add(LaunchPortOption);
        root.Add(new Option<string>("--environment") { Hidden = true });
        root.Add(new Option<string>("--contentRoot") { Hidden = true });
        root.Add(new Option<string>("--applicationName") { Hidden = true });
    }

    /// <summary>
    ///     The two security knobs, and why they are one node: <c>access</c> bounds what a caller may
    ///     do to a project's rows, <c>scope</c> bounds which disk paths the server may read. Both are
    ///     server-enforced refusals, so an operator looks for them together.
    /// </summary>
    private static Command SecurityCommand()
    {
        var access = new Command("access",
            "Access mode: ro reads, rw writes, full deletes; a project override beats the default");
        var defaultCmd = new Command("default",
            "The global default access mode, used when a project has no override")
        {
            new Command("set", "Sets the global default access mode") { new Argument<string>("mode") { HelpName = "ro|rw|full" } },
            new Command("list", "Shows the effective global default: the stored value, else rw")
        };
        access.Add(defaultCmd);
        access.Add(new Command("set", "Sets a project's access mode; '*' targets the global default")
            { new Argument<string>("project-id") { HelpName = "project-id|*" }, new Argument<string>("mode") { HelpName = "ro|rw|full" } });
        access.Add(new Command("unset", "Drops a project override so the global default applies again")
            { new Argument<string>("project-id") { HelpName = "project-id|*" } });
        access.Add(new Command("list", "Lists the default and every project override"));

        var scope = new Command("scope",
            "Disk read allowlist: the paths ingest, watches and the watcher may read; empty by default")
        {
            new Command("add", "Adds an absolute path to the allowlist; a directory covers its subdirectories")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("remove", "Removes a path from the allowlist")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("list", "Lists every target's allowlist, or one target's when a target is given")
                { new Argument<string?>("target") { HelpName = "project-id|*", Arity = ArgumentArity.ZeroOrOne } }
        };

        return new Command("security",
            "Security settings: who may change a project, and which paths the server may read")
        {
            access,
            scope
        };
    }

    /// <summary>
    ///     `model` commands: `model embedding set` selects the memory bank's embedding engine;
    ///     `model code set` selects the code corpus's embedding engine; `model download` fetches
    ///     models from Hugging Face into &lt;data-root&gt;/models/. Selecting an engine re-embeds the bank
    ///     or invalidates rows, so it is an operation and stays out of `settings model` (ADR-0076).
    /// </summary>
    private static Command ModelCommand() =>
        new("model", "Embedding engine selection and download; configuration is under 'settings model'")
        {
            new Command("embedding", "Memory bank embedding engine; configuration is under 'settings model embedding'")
            {
                new Command("set",
                    "Selects the memory embedding engine and re-embeds the bank; blocks reads until done")
                {
                    new Command("local", "Embeds in-process with the bundled ONNX model; optional path overrides it")
                        { new Argument<string?>("path") { HelpName = "path", Arity = ArgumentArity.ZeroOrOne } },
                    new Command("openai", "Routes through an OpenAI-compatible endpoint; the key comes from --api-key")
                    {
                        new Argument<string>("model") { HelpName = "model-id" }, new Argument<string?>("base-url") { HelpName = "url", Arity = ArgumentArity.ZeroOrOne },
                        new Option<string>("--api-key") { Description = "API key persisted in the settings table", HelpName = "key" },
                        new Option<int?>("--dims") { Description = "Output dimension the endpoint returns; sqlite-vec cannot infer it", HelpName = "n" }
                    }
                }
            },
            new Command("code", "Code corpus embedding engine, local only; configuration is under 'settings model code'")
            {
                new Command("set", "Activates a model for the code corpus")
                {
                    // Quoted to users from the search warning, doctor, the MCP instructions and the docs.
                    new Command("default",
                        "Activates the bundled model for the code corpus and marks its rows pending"),
                    new Command("local",
                        "Activates a manifest directory for the code corpus and marks its rows pending")
                    {
                        new Argument<string>("dir") { HelpName = "dir" }
                    }
                }
            },
            new Command("download",
                "Downloads a Hugging Face model with SHA-256 pins; does not activate it")
            {
                new Argument<string>("repo-id") { HelpName = "repo-id" },
                new Option<string>("--revision") { Description = "Revision to resolve; default main", HelpName = "revision" },
                new Option<string[]>("--file")
                    { Description = "Download this repo-relative file instead of onnx/model.onnx; repeatable", HelpName = "path" },
                new Option<string>("--dir") { Description = "Target directory; default <data-root>/models/<slug>", HelpName = "path" },
                new Option<bool>("--dry-run") { Description = "Resolve and print files, sizes and SHA-256 pins without downloading anything" },
                new Option<bool>("--yes") { Description = "Skip the size confirmation for downloads larger than 500 MB" }
            }
        };

    private static Command SettingsModelCommand()
    {
        var model = new Command("model", "Embedding engine configuration")
        {
            new Command("embedding", "Memory bank embedding engine configuration")
            {
                new Command("reset", "Back to no engine, so search is FTS5-only; the code engine is untouched")
            },
            new Command("code", "Code corpus embedding engine configuration")
            {
                new Command("reset", "Deletes only the code engine rows; the memory engine is untouched")
            },
            new Command("threads",
                "Embedding thread cap; 0 lets ONNX Runtime choose, unset uses half the cores")
            {
                new Argument<string>("n") { HelpName = "n" }
            },
            new Command("device",
                "Where local embedding runs: auto, gpu, cpu, mlx, coreml or cuda plus a library path")
            {
                new Argument<string>("device") { HelpName = string.Join('|', EmbeddingDeviceSetting.Values) },
                new Argument<string?>("path") { HelpName = "path-to-provider-library", Arity = ArgumentArity.ZeroOrOne }
            },
            new Command("list", "Shows the memory engine, and the code engine rows when they are set")
        };

        return model;
    }

    /// <summary>
    ///     The search algorithm's knobs, one command per parameter, plus the two switches that gate
    ///     the read path: the no-fusion-regression reorder (ADR-0078) and the query guard (ADR-0040).
    ///     A parameter's value is its argument; <c>search list</c> is the only read verb (ADR-0167),
    ///     so no parameter carries its own <c>show</c>.
    /// </summary>
    private static Command SearchCommand()
    {
        var search = new Command("search",
            "Search algorithm parameter configuration: fusion, weights, windows and thresholds")
        {
            SearchParameter("rrfk",
                "RRF cut-off k; a larger k flattens rank influence; integer 1 or more, default 60"),
            SearchParameter("fts-weight",
                "Weight of the keyword leg in RRF fusion; integer 0 or more, default 1"),
            SearchParameter("vector-weight",
                "Weight of the vector leg in RRF fusion; integer 0 or more, default 1"),
            SearchParameter("source-lambda",
                "Boost for a chunk whose sibling sits next to it; 0 to 1, default 0.1"),
            SearchParameter("consolidation",
                "Sibling visibility floor and weak-sibling merge gap; 0 or more, default 0.1"),
            SearchParameter("doc-formula",
                "Document score taken from its chunks: max or sum, default max", "max|sum"),
            SearchParameter("window",
                "Candidates per modality before fusion: max3x100 or max5x50, default max3x100", "max3x100|max5x50"),
            SearchParameter("alpha", "Dual-vector structure alpha; 0 to 1, default 0.5"),
            new Command("fusion",
                "No-fusion-regression reorder; off by default, enable arms it and records evidence")
            {
                new Command("enable", "Arms the reorder and its evidence collection; not the default"),
                new Command("disable", "Back to the baseline fusion, which is the default"),
                new Command("list", "Shows whether the reorder is armed, and names the default")
            }
        };

        var guard = new Command("guard",
            "Query guard: refuses a query that is machine output, annotates log-like text")
        {
            new Command("enable", "Arms the query guard, which is the default"),
            new Command("disable", "Disarms the query guard; every query runs untouched"),
            new Command("shadow",
                "Shadow mode records verdicts without refusing or annotating; off by default")
            {
                new Command("enable", "Arms shadow mode"),
                new Command("disable", "Disarms shadow mode, so the guard acts on its verdicts")
            },
            new Command("list", "Shows whether the query guard and shadow mode are enabled")
        };
        search.Add(guard);

        search.Add(new Command("list", "Shows every search parameter with its stored value or its default"));
        return search;
    }

    private static Command SearchParameter(string name, string description, string valueHelp = "value") => new(name, description) { new Argument<string>("value") { HelpName = valueHelp } };

    /// <summary>
    ///     The noise_entries table is data, not configuration, so summarizing it stays top level while
    ///     its kill switch lives under maintenance (ADR-0167).
    /// </summary>
    private static Command NoiseCommand() =>
        new("noise", "Rejected writes kept as training data; the filter is configured under 'settings maintenance noise'")
        {
            new Command("entries", "Summarizes noise_entries, the training-data source for a future noise learner")
        };

    private static Command SyncCommand()
    {
        var sync = new Command("sync", "Cloud sync configuration");
        var add = new Command("add", "Adds a cloud sync target");
        var s3 = new Command("s3",
            "S3-compatible endpoint; --cli uses the AWS credential chain instead of stored keys")
        {
            new Argument<string>("url") { HelpName = "url" },
            new Option<string>("--bucket") { Description = "S3 bucket name", HelpName = "name", Required = true },
            new Option<string>("--region") { Description = "S3 region", HelpName = "name" },
            new Option<string>("--object-key") { Description = "S3 object key, default memory-<projectId>.db", HelpName = "key" },
            new Option<bool>("--cli") { Description = "Use the AWS default credential chain; no key prompts" }
        };
        add.Add(s3);
        var azure = new Command("azure",
            "Azure Blob container; --cli uses DefaultAzureCredential instead of a prompt")
        {
            new Argument<string>("container") { HelpName = "name" },
            new Option<string>("--object-key") { Description = "Azure blob name, default memory-<projectId>.db", HelpName = "key" },
            new Option<bool>("--cli") { Description = "Use DefaultAzureCredential; no connection-string prompt" },
            new Option<string>("--account") { Description = "Azure storage account name, required with --cli", HelpName = "name" }
        };
        add.Add(azure);
        sync.Add(add);
        sync.Add(new Command("remove", "Back to sync off"));
        sync.Add(new Command("list", "Shows the sync configuration, with its keys redacted"));
        return sync;
    }

    private static Command EncryptionCommand()
    {
        var encryption = new Command("encryption", "Bank encryption source configuration");
        var bitwarden = new Command("bitwarden",
            "Configures Bitwarden Secrets Manager as the key source and rekeys the bank")
        {
            new Option<string>("-t") { Description = "Access token for this run only, never persisted; defaults to BWS_ACCESS_TOKEN", HelpName = "token" }
        };
        encryption.Add(bitwarden);
        encryption.Add(new Command("1password",
            "Configures the 1Password CLI as the key source and rekeys the bank"));
        encryption.Add(new Command("list", "Shows the current encryption source"));
        encryption.Add(new Command("unset",
            "Returns to the env default; rekeys the bank when the passphrase is set"));
        encryption.Add(new Command("migrate", "Rekeys a bank still encrypted under the old key derivation"));
        return encryption;
    }

    /// <summary>
    ///     Explicit repair jobs the server runs on its own maintenance cycle. The CLI only asks for
    ///     the job; it never writes the bank.
    /// </summary>
    private static Command RepairCommand() =>
        new("repair",
            "Fixes bank-state drift by asking the server to repair it; every verb reports first")
        {
            new Command("chunk-index",
                "Reports chunk positions that drifted from document order; --apply fixes them")
            {
                new Option<bool>("--apply") { Description = "Ask the server to fix the positions on its next maintenance poll" }
            },
            new Command("reingest",
                "Reports files a chunker change made unreproducible; --apply re-ingests them on the server")
            {
                new Option<bool>("--apply") { Description = "Ask the server to re-ingest the files on its next maintenance poll" }
            },
            new Command("project-ids",
                "Diagnoses fragment project ids naming one project; --apply folds them")
            {
                new Option<bool>("--apply") { Description = "Ask the server to fold the ids on its next maintenance poll" },
                new Option<bool>("--queue-only") { Description = "With --apply: queue one request and exit without waiting for the run to converge" },
                new Option<bool>("--diagnose") { Description = "Show the id clusters without queueing anything, which is the default" },
                new Option<string?>("--map")
                    { Description = "JSON alias map override; defaults to <data-root>/project-id-map.json, else the empty map", HelpName = "path" }
            }
        };

    /// <summary>Lookup-before-mint for project ids: find one by name, check one, or register one. Never reads stdin.</summary>
    private static Command ProjectCommand() =>
        new("project", "Project ids: look one up by repository name, check one, or register one")
        {
            new Command("id", "The project id every memory call is scoped to")
            {
                new Command("register", "Registers a project id; an id already registered, or an alias of one, prints the id it resolves to")
                {
                    new Argument<string>("id") { HelpName = "project-id" },
                    new Option<string>("--name") { Description = "Repository name to record; fills an unset name, never overwrites one", HelpName = "name" }
                },
                new Command("get", "Prints the one project id registered under a name; exits 18 or 19")
                {
                    new Option<string>("--name") { Description = "Repository name, matched exactly and case-sensitively", HelpName = "name", Required = true }
                },
                new Command("check", "Prints whether a project id is known, unknown or retired; exit 18 unless known")
                {
                    new Argument<string>("id") { HelpName = "project-id" }
                }
            }
        };

    /// <summary>
    ///     Checks the bank for schema/version drift without changing it. Use this when a bank looks
    ///     mismatched or a search result feels wrong.
    /// </summary>
    private static Command DoctorCommand() =>
        new("doctor",
            "Shows bank schema and version, code engine state and embedding settings; read-only");

    /// <summary>
    ///     The bank's error log (ADR-0156): `dump` reads it and `prune` sheds it. A read-only verb that
    ///     also deleted would be a trap, so pruning is its own verb rather than a `--clean` flag.
    /// </summary>
    private static Command LogsCommand()
    {
        var dump = new Command("dump",
            "Prints the bank error log with each entry's stack, app version and settings snapshot")
        {
            new Option<string?>("--since")
                { Description = "Only entries at or after this point: a span back from now, or an instant", HelpName = "span|instant" },
            new Option<string?>("--until") { Description = "Only entries at or before this point, in the same forms", HelpName = "span|instant" },
            new Option<string?>("--level") { Description = "Only this level: Warning, Error or Critical", HelpName = "level" },
            new Option<string?>("--project-id") { Description = "Only entries recorded for this project", HelpName = "id" },
            new Option<string?>("--trace-id") { Description = "Only entries with this trace id, 32 lowercase hex", HelpName = "hex" },
            new Option<int?>("--limit") { Description = "Most entries to print, 1 to 10000; default 100", HelpName = "N" }
        };

        return new Command("logs",
            "The bank error log: 'logs dump' reads it, 'logs prune' sheds it")
        {
            dump,
            new Command("prune",
                "Rolls up and deletes the log rows past the retention window, as the server reaper does")
        };
    }

    /// <summary>The project decision graph, read and written only through the server.</summary>
    private static Command DecisionsCommand()
    {
        var register = new Command("register",
            "Registers a task before its first decision; the CLI generates the request ids")
        {
            ProjectIdOption(),
            new Option<string>("--task-id") { Description = "The task's identity", HelpName = "task", Required = true },
            new Option<string>("--title") { Description = "The task's title", HelpName = "text", Required = true },
            new Option<string?>("--source-ref") { Description = "Where the task is tracked, as a URI; never fetched", HelpName = "uri" },
            new Option<string?>("--session-id") { Description = "The writing session, for an exact retry", HelpName = "id" },
            new Option<string?>("--request-id") { Description = "The request identity, for an exact retry", HelpName = "id" }
        };

        var record = new Command("record",
            "Records one decision under a registered task, from a JSON file named by --input")
        {
            ProjectIdOption(),
            new Option<string>("--task-id") { Description = "The registered task the decision belongs to", HelpName = "task", Required = true },
            new Option<string>("--input") { Description = "A JSON file holding the decision's fields", HelpName = "path", Required = true },
            new Option<string?>("--session-id") { Description = "The writing session, for an exact retry", HelpName = "id" },
            new Option<string?>("--request-id") { Description = "The request identity, for an exact retry", HelpName = "id" }
        };

        var get = new Command("get",
            "Prints one decision, its current version or every version with --history")
        {
            new Argument<string>("decision") { Description = "The decision's id" },
            ProjectIdOption(),
            new Option<bool>("--history") { Description = "Include every version, not only the current one" },
            ChoiceOption("--format", "json", "json", "markdown")
        };

        var query = new Command("query",
            "Prints matching decision summaries; with no text it lists every decision by id")
        {
            ProjectIdOption(),
            new Option<string?>("--query") { Description = "Literal search text, 1 to 2000 characters", HelpName = "text" },
            new Option<string?>("--category") { Description = "Only decisions in this category", HelpName = "category" }
        };

        var export = new Command("export",
            "Writes the complete decision snapshot as JSON or Markdown; plaintext, even encrypted")
        {
            ProjectIdOption(),
            ChoiceOption("--format", "json", "json", "markdown"),
            new Option<string?>("--output") { Description = "Publish to this file atomically instead of stdout; owner-only on POSIX", HelpName = "path" },
            new Option<bool>("--force") { Description = "Replace an existing --output file" }
        };
        AddTaskSelection(export);

        var preview = new Command("preview",
            "Prints a compact, budgeted summary of the selected tasks' decisions and links")
        {
            ProjectIdOption(),
            ChoiceOption("--format", "text", "text", "json"),
            new Option<int?>("--max-decisions") { Description = "Decisions shown, 1 to 100; server default 20", HelpName = "N" },
            new Option<int?>("--max-edges") { Description = "Edges shown, 0 to 200; server default 30", HelpName = "N" },
            new Option<int?>("--max-chars") { Description = "Text budget in Unicode scalar values, 1000 to 50000; server default 12000", HelpName = "N" }
        };
        AddTaskSelection(preview);

        var import = new Command("import-semantica",
            "Imports a Semantica export_graph file into the decision graph; a dry run unless --apply")
        {
            ProjectIdOption(),
            new Option<string>("--input") { Description = "The Semantica export_graph JSON file", HelpName = "path", Required = true },
            new Option<string>("--mapping") { Description = "The mapping JSON file", HelpName = "path", Required = true },
            new Option<bool>("--apply") { Description = "Write the import; without it the command only previews" },
            new Option<string?>("--request-id") { Description = "With --apply: the request identity, for an exact retry", HelpName = "id" },
            new Option<string?>("--session-id") { Description = "With --apply: the writing session; default the request id", HelpName = "id" },
            new Option<string?>("--source-digest") { Description = "With --apply: the sourceDigest the preview reported", HelpName = "hex" },
            new Option<string?>("--mapping-digest") { Description = "With --apply: the mappingDigest the preview reported", HelpName = "hex" },
            new Option<long?>("--expected-project-revision") { Description = "With --apply: the projectRevision the preview reported", HelpName = "N" }
        };

        return new Command("decisions",
            "The project decision graph through the server: register, record, query, export")
        {
            new Command("task", "Decision tasks: the unit export and preview select by") { register },
            record,
            get,
            query,
            export,
            preview,
            import
        };
    }

    private static Option<string> ProjectIdOption() => new("--project-id") { Description = "The project the decisions belong to", HelpName = "id", Required = true };

    private static Option<string> ChoiceOption(string name, string defaultValue, params string[] choices)
    {
        var option = new Option<string>(name)
        {
            Description = $"Output format: {string.Join('|', choices)}; default {defaultValue}",
            HelpName = "format",
            DefaultValueFactory = _ => defaultValue
        };
        option.AcceptOnlyFromAmong(choices);
        return option;
    }

    /// <summary>--tasks N, --all and repeated --task-id: at most one of them; none means the server's default (the latest task).</summary>
    private static void AddTaskSelection(Command command)
    {
        var tasks = new Option<int?>("--tasks") { Description = "The latest N registered tasks, not N decisions; 1 to 1000", HelpName = "N" };
        var all = new Option<bool>("--all") { Description = "Every task in the project" };
        var taskIds = new Option<string[]>("--task-id") { Description = "A named task; repeat for several, up to 100", HelpName = "task" };
        tasks.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<int?>() is { } count and (< 1 or > 1000))
            {
                result.AddError($"--tasks must be between 1 and 1000, got {count}.");
            }
        });
        command.Add(tasks);
        command.Add(all);
        command.Add(taskIds);
        command.Validators.Add(result =>
        {
            var chosen = new[] { result.GetResult(tasks), result.GetResult(all), result.GetResult(taskIds) }
                .Where(option => option is { Implicit: false })
                .ToArray();
            if (chosen.Length > 1)
            {
                chosen[^1]!.AddError("Choose only one of --tasks, --all or --task-id.");
            }
        });
    }

    /// <summary>The watches table is data, not configuration, so registering and listing watches stays top level.</summary>
    private static Command WatchCommand() =>
        new("watch",
            "Registered watches: add, remove, status and the registration list; configured in settings")
        {
            new Command("add",
                    "Registers a file or directory to be mirrored into memory; the same checks as add_watch")
                { new Argument<string>("project-id") { HelpName = "project-id" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("remove", "Removes a watch; removing a path that is not watched is a no-op")
                { new Argument<string>("project-id") { HelpName = "project-id" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("status",
                    "Shows each watch's live state, last sync and last error")
                { new Argument<string?>("project-id") { HelpName = "project-id", Arity = ArgumentArity.ZeroOrOne } },
            new Command("registered",
                    "Lists every registered watch: project, path, registered at, last change")
                { new Argument<string?>("project-id") { HelpName = "project-id", Arity = ArgumentArity.ZeroOrOne } }
        };

    private static Command SettingsWatchCommand() =>
        new("watch", "Watch configuration: enable, concurrency and removal per target; registers nothing")
        {
            new Command("enable", "Enables or disables watching for a target; registers no watch")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<bool>("enabled") { HelpName = "true|false", Arity = ArgumentArity.ExactlyOne } },
            new Command("disable", "Alias for enable with false")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<bool>("enabled") { HelpName = "true|false", Arity = ArgumentArity.ExactlyOne } },
            new Command("concurrency", "Watcher concurrency, 1 to 16, default 4")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<int>("value") { HelpName = "1..16" } },
            new Command("remove", "Removes every watch config row for a target")
                { new Argument<string>("target") { HelpName = "project-id|*" } },
            new Command("list", "Shows each target's watch configuration: enabled, concurrency, scope")
        };

    /// <summary>`share candidates list|reject`: the operator's review of the propose tier, served by the running server.</summary>
    private static Command ShareCommand()
    {
        var list = new Command("list",
            "Lists the propose tier: candidates awaiting review, ranked by score")
        {
            new Option<string?>("--project-id") { Description = "The project whose queue to list; omit with --all-projects", HelpName = "id" },
            new Option<int>("--limit") { Description = "Maximum rows; default 50", HelpName = "n", DefaultValueFactory = _ => 50 },
            new Option<bool>("--full") { Description = "Prints each candidate's full value instead of a preview" },
            new Option<bool>("--all-projects") { Description = "Lists every project's queue; required when --project-id is omitted" }
        };
        var reject = new Command("reject",
            "Removes candidates from the propose tier; without --hash it clears the queue")
        {
            new Option<string>("--project-id") { Description = "The project whose queue to change", HelpName = "id", Required = true },
            new Option<string?>("--hash") { Description = "The candidate to reject; omit to clear the whole queue", HelpName = "hash" }
        };
        return new Command("share", "Shared-tier operations through the running server")
        {
            new Command("candidates", "The propose tier: candidates the extraction pass or share_memory queued")
            {
                list,
                reject
            }
        };
    }

    /// <summary>`extract prune` deletes promotion_queue rows (ADR-0023), so it is an operation.</summary>
    private static Command ExtractCommand() =>
        new("extract",
            "Shared-extraction operations: prune the promotion queue; configured in settings")
        {
            new Command("prune",
                    "Reports promotion-queue rows whose backing entry is gone; --apply removes them")
                { new Option<bool>("--apply") { Description = "Removes the orphaned rows instead of only reporting them" } }
        };

    private static Option<string> CreateFormatOption()
    {
        var option = new Option<string>("--format")
        {
            Description = "Entry format: hermes|claude|all",
            HelpName = "format",
            DefaultValueFactory = _ => "hermes"
        };
        option.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string>();
            if (value is not ("hermes" or "claude" or "all"))
            {
                result.AddError($"Cannot parse argument '{value}' as an entry format: expected hermes|claude|all.");
            }
        });
        return option;
    }

    private static Option<string> CreateIdleTimeoutOption()
    {
        var option = new Option<string>("--idle-timeout")
        {
            Description = "Idle shutdown span: 90s/30m/4h/1d; 0 disables",
            HelpName = "span"
        };
        option.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string>();
            if (!IdleTimeoutParser.TryParse(value, out _))
            {
                result.AddError($"Cannot parse argument '{value}' as an idle timeout: expected 90s/30m/4h/1d or 0 (disabled).");
            }
        });
        return option;
    }

    /// <summary>
    ///     Bank maintenance, split by what it maintains: `store` is the bank file and the drain cap,
    ///     `memory` the shared-extraction service, `sweep` the expired-entry reaper and `noise` the
    ///     pre-write filter (ADR-0167). All four are rules the server applies on its own, which is
    ///     what separates them from the top-level operations that change the bank on request.
    /// </summary>
    private static Command MaintenanceCommand() =>
        new("maintenance",
            "Bank maintenance: the store, the memory extraction service, the reaper and the noise filter")
        {
            StoreMaintenanceCommand(),
            MemoryMaintenanceCommand(),
            SweepMaintenanceCommand(),
            NoiseMaintenanceCommand()
        };

    private static Command StoreMaintenanceCommand() =>
        new("store", "Bank file maintenance: WAL checkpoint, vacuum and the embed drain cap")
        {
            new Command("interval", "WAL checkpoint cadence in minutes; positive integer, default 60")
                { new Argument<string>("minutes") { HelpName = "minutes" } },
            new Command("vacuum-interval", "VACUUM and ANALYZE cadence in days; positive integer, default 7")
                { new Argument<string>("days") { HelpName = "days" } },
            new Command("embed-rows-per-run",
                    $"Embed drain rows per pass, both corpora; {BankMaintenanceConfigKeys.MinEmbedRowsPerRun} to {BankMaintenanceConfigKeys.MaxEmbedRowsPerRun}, default {BankMaintenanceConfigKeys.DefaultEmbedRowsPerRun}")
                { new Argument<string>("rows") { HelpName = "rows" } },
            new Command("list", "Shows the checkpoint interval, the vacuum interval and the embed rows per run")
        };

    private static Command MemoryMaintenanceCommand() =>
        new("memory",
            "The memory extraction service: its mode, cadence, queue capacity and exclusions")
        {
            new Command("enable", "Enables or disables the background extraction service; disabled by default")
                { new Argument<bool>("enabled") { HelpName = "true|false", Arity = ArgumentArity.ExactlyOne } },
            new Command("mode", "propose logs the ranked candidates; promote shares them; default propose")
                { new Argument<string>("mode") { HelpName = "propose|promote" } },
            new Command("interval", "Extraction pass interval in minutes; positive integer, default 30")
                { new Argument<string>("minutes") { HelpName = "minutes" } },
            new Command("capacity", "Propose-queue capacity across projects; positive integer, default 1000")
                { new Argument<string>("capacity") { HelpName = "capacity" } },
            new Command("auto-promote-threshold", "Score at or above which a candidate shares itself; 0 to 4, or off")
                { new Argument<string>("threshold") { HelpName = "score|off" } },
            new Command("exclude", "Source-file prefixes kept out of extraction candidacy")
            {
                new Command("add", "Adds a source-file prefix to the exclusion list")
                    { new Argument<string>("prefix") { HelpName = "prefix" } },
                new Command("remove", "Removes a source-file prefix from the exclusion list")
                    { new Argument<string>("prefix") { HelpName = "prefix" } },
                new Command("list", "Shows the excluded source-file prefixes")
            },
            new Command("list", "Shows enabled, mode, interval, capacity and threshold in one call")
        };

    private static Command SweepMaintenanceCommand() =>
        new("sweep", "Expired-entry reaper: its kill switch, cadence and the rating it deletes below")
        {
            new Command("enable", "Arms the background reaper, which is the default"),
            new Command("disable", "Disarms the reaper; nothing is deleted until it is enabled again"),
            new Command("interval-hours", "Reaper cadence in hours, 1 to 8760, default 24; applies without a restart")
                { new Argument<string>("hours") { HelpName = "hours" } },
            new Command("threshold", "Rating below which an expired entry is deleted; 0 to 1, default 0.3")
                { new Argument<string>("threshold") { HelpName = "0..1" } },
            new Command("list", "Shows the whole policy: enabled, interval hours and threshold")
        };

    private static Command NoiseMaintenanceCommand() =>
        new("noise", "Pre-write noise rejection: its kill switch; rejected writes land in noise_entries")
        {
            new Command("enable", "Arms pre-write noise rejection, which is the default"),
            new Command("disable", "Disarms it, so every write is stored"),
            new Command("list", "Shows whether pre-write noise rejection is enabled")
        };

    private static Command MetricsCommand() =>
        new("metrics", "Metrics writer configuration: buffer capacity, flush cadence and hot retention")
        {
            new Command("buffer-capacity",
                    $"Measurement buffer capacity; at most {MetricsConfigKeys.MaxBufferCapacity}, default {MetricsConfigKeys.DefaultBufferCapacity}; on restart")
                { new Argument<string>("capacity") { HelpName = "capacity" } },
            new Command("flush-interval",
                    $"Metrics flush interval in seconds; positive integer, default {MetricsConfigKeys.DefaultFlushIntervalSeconds}")
                { new Argument<string>("seconds") { HelpName = "seconds" } },
            new Command("retention",
                    $"Hot metrics-table retention in days; at most {MetricsConfigKeys.MaxRetentionDays}, default {MetricsConfigKeys.DefaultRetentionDays}")
                { new Argument<string>("days") { HelpName = "days" } },
            new Command("list", "Shows the buffer capacity, the flush interval and the retention")
        };

    private static Command ServeCommand()
    {
        var serve = new Command("serve",
            $"Serves the MCP endpoint over HTTP in the foreground; 'serve observability' prints a monitoring command")
        {
            ServePortOption,
            ServeIdleTimeoutOption,
            ServeMcpEntryOption,
            ServeFormatOption,
            ServeRestartOption,
            ObservabilityCommand()
        };
        // SetAction exists only because System.CommandLine requires a subcommand unless the
        // command declares its own action; Program.cs actually routes on CommandPath. Do not remove.
        serve.SetAction(_ => ErrorCode.Ok.Success);
        return serve;
    }

    private static Command ObservabilityCommand()
    {
        var kind = new Argument<string>("kind")
        {
            HelpName = "counters|trace|otlp|pid",
            Description = "What to print: counters: dotnet-counters, trace: dotnet-trace, otlp: the endpoint, pid: the process id"
        };
        kind.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<string>();
            if (value is not ("counters" or "trace" or "otlp" or "pid"))
            {
                result.AddError($"Cannot parse argument '{value}' as an observability kind: expected counters|trace|otlp|pid.");
            }
        });

        return new Command("observability",
            "Prints a monitoring command for the live server: counters, trace, otlp or pid")
        {
            kind,
            ObservabilityPortOption
        };
    }

    private static Option<int> CreateObservabilityPortOption()
    {
        var option = new Option<int>("--port")
        {
            Description = "Port of the running serve process to query",
            HelpName = "port",
            DefaultValueFactory = _ => 7721
        };
        option.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<int>();
            switch (value)
            {
                case 0:
                    result.AddError("Cannot parse argument '0' as --port: 0 means \"any free port\" and cannot be dialled; pass the port of the running serve process.");
                    break;
                case < 1 or > 65535:
                    result.AddError($"Cannot parse argument '{value}' as --port: expected 1-65535.");
                    break;
            }
        });
        return option;
    }
}
