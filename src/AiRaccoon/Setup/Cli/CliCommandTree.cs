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
        string.Join('|', new[] { nameof(McpTransport.Proxy), nameof(McpTransport.Http) }.Select(name => name.ToLowerInvariant()));

    /// <summary>
    ///     The root launch --port (shared with the bare launch root); serve reads it instance-based
    ///     as its fallback when serve's own --port is absent (docs/plans/2026-08-06-http-serve-mode-plan.md R7/R12).
    /// </summary>
    internal static readonly Option<int> LaunchPortOption = new("--port")
    {
        Description = "HTTP backend port; a proven listener there is attached to, otherwise one is started on it (1-65535)",
        HelpName = "port",
        DefaultValueFactory = _ => 7721
    };

    internal static readonly Option<int> ServePortOption = new("--port")
    {
        Description = "HTTP port to bind; 0 picks a random free port",
        HelpName = "port",
        DefaultValueFactory = _ => 7721
    };

    internal static readonly Option<string> ServeIdleTimeoutOption = CreateIdleTimeoutOption();

    internal static readonly Option<bool> ServeMcpEntryOption = new("--mcp-entry")
    {
        Description = "Print the MCP client config entry for the bound URL"
    };

    /// <summary>Cycles the server already on the port instead of attaching to it (ADR-0022).</summary>
    internal static readonly Option<bool> ServeRestartOption = new("--restart")
    {
        Description = $"Stop the {ToolName.Command} server already on the port and serve in its place (a plain start when none is)"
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
    ///     subsystem is a node here, not a new top-level family nobody remembers to add.
    /// </summary>
    private static Command SettingsCommand() =>
        new("settings",
            "Runtime configuration, one node per subsystem. Operations live at the top level: 'watch registered', 'extract prune', 'noise entries', 'model embedding set', 'model code set', 'encryption', 'serve'.")
        {
            AccessCommand(),
            SettingsModelCommand(),
            RetrievalCommand(),
            SweepCommand(),
            SettingsNoiseCommand(),
            QueryGuardCommand(),
            SyncCommand(),
            IngestCommand(),
            SettingsWatchCommand(),
            SettingsExtractCommand(),
            MaintenanceCommand(),
            PerformanceCommand()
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
            Description = "MCP transport; proxy (default) relays to one HTTP backend",
            HelpName = TransportHelpName
        });
        root.Add(new Option<string>("--data-root") { Description = "Bank data root (must precede the verb)", HelpName = "path" });
        root.Add(new Option<InstallScope>("--install-scope") { Description = "Install scope (must precede the verb)", HelpName = "user|project" });
        root.Add(new Option<bool>("--quiet") { Description = "Quiet mode: Warning and above go to a file beside the bank, nothing reaches stdout/stderr" });
        root.Add(new Option<string>(LogLevelSetting.OptionName)
        {
            Description = $"Log level for the console, and for the quiet-mode file log under --quiet (warning unless {LogLevelSetting.EnvironmentVariable} says otherwise)",
            HelpName = "trace|debug|information|warning|error|critical"
        });
        root.Add(LaunchPortOption);
        root.Add(new Option<string>("--environment") { Hidden = true });
        root.Add(new Option<string>("--contentRoot") { Hidden = true });
        root.Add(new Option<string>("--applicationName") { Hidden = true });
    }

    private static Command AccessCommand()
    {
        var access = new Command("access", "Access-mode configuration (per-project overrides the global default)");
        var defaultCmd = new Command("default", "Global default access mode")
        {
            new Command("set", "Sets the global default") { new Argument<string>("mode") { HelpName = "ro|rw|full" } },
            new Command("show", "Shows the effective global default (row value, else rw)")
        };
        access.Add(defaultCmd);
        access.Add(new Command("set", "Sets a per-project override; '*' targets the global default")
            { new Argument<string>("project-id") { HelpName = "project-id|*" }, new Argument<string>("mode") { HelpName = "ro|rw|full" } });
        access.Add(new Command("unset", "Drops a per-project override (falls back to the default)") { new Argument<string>("project-id") { HelpName = "project-id|*" } });
        var accessList = new Command("list", "Lists the default and every override");
        accessList.Aliases.Add("show");
        access.Add(accessList);
        return access;
    }

    /// <summary>
    ///     `model` commands: `model embedding set` selects the memory bank's embedding engine;
    ///     `model code set` selects the code corpus's embedding engine; `model download` fetches
    ///     models from Hugging Face into &lt;data-root&gt;/models/.
    /// </summary>
    private static Command ModelCommand() =>
        new("model", "Embedding engine selection (for memory embeddings or code corpus); configuration is under 'settings model'")
        {
            new Command("embedding", "Memory bank embedding engine; configuration is under 'settings model embedding'")
            {
                new Command("set",
                    "Sets the memory embedding engine and re-embeds the bank. Blocks all reads and writes until done — minutes on a large bank")
                {
                    new Command("local", "Embeds in-process with the bundled ONNX model; optional path overrides it")
                        { new Argument<string?>("path") { HelpName = "path", Arity = ArgumentArity.ZeroOrOne } },
                    new Command("openai", "Routes through an OpenAI-compatible endpoint; key via --api-key (persisted in settings)")
                    {
                        new Argument<string>("model") { HelpName = "model-id" }, new Argument<string?>("base-url") { HelpName = "url", Arity = ArgumentArity.ZeroOrOne },
                        new Option<string>("--api-key") { Description = "API key persisted in the settings table", HelpName = "key" },
                        new Option<int?>("--dims") { Description = "Output dimension the endpoint returns (sqlite-vec cannot infer it)", HelpName = "n" }
                    }
                }
            },
            new Command("code", "Code corpus embedding engine (local only in v1); configuration is under 'settings model code'")
            {
                new Command("set", "Activates a model for the code corpus")
                {
                    // Quoted to users from the search warning, doctor, the MCP instructions and the docs.
                    new Command("default",
                        "Activates the bundled embedding model (granite-embedding-small-english-r2, the same one memory uses) " +
                        "for the code corpus and invalidates its embedded rows to 'pending'. Nothing is downloaded."),
                    new Command("local",
                        "Activates a manifest directory for the code corpus and invalidates its embedded rows to 'pending'. " +
                        "Any manifest dimension is accepted — vec_code is reconciled to it.")
                    {
                        new Argument<string>("dir") { HelpName = "dir" }
                    }
                }
            },
            new Command("download",
                "Downloads a Hugging Face embedding model into <data-root>/models/<slug> with SHA-256 pins. Does NOT activate — 'model embedding set local <dir>' or 'model code set local <dir>' is the next step.")
            {
                new Argument<string>("repo-id") { HelpName = "repo-id" },
                new Option<string>("--revision") { Description = "Revision to resolve (default main)", HelpName = "revision" },
                new Option<string[]>("--file")
                    { Description = "Download this repo-relative file instead of auto-selecting onnx/model.onnx (repeatable; external-data siblings are still enumerated)", HelpName = "path" },
                new Option<string>("--dir") { Description = "Target directory (default <data-root>/models/<slug>)", HelpName = "path" },
                new Option<bool>("--dry-run") { Description = "Resolve and print files, sizes and SHA-256 pins without downloading anything" },
                new Option<bool>("--yes") { Description = "Skip the size confirmation for downloads larger than 500 MB" }
            }
        };

    private static Command SettingsModelCommand()
    {
        var model = new Command("model", "Embedding engine configuration (the engine itself is selected by 'model embedding set' or 'model code set')");

        var embedding = new Command("embedding", "Memory bank embedding engine configuration");
        var embeddingReset = new Command("reset", "Back to default: no engine (FTS5-only search). Never touches the code engine's rows — see 'settings model code reset'.");
        embeddingReset.Aliases.Add("unset");
        embeddingReset.Aliases.Add("remove");
        embedding.Add(embeddingReset);
        var embeddingShow = new Command("show", "Shows the configured memory embedding provider/model/baseUrl/dims");
        embeddingShow.Aliases.Add("list");
        embedding.Add(embeddingShow);
        model.Add(embedding);

        var code = new Command("code", "Code corpus embedding engine configuration (the engine itself is selected by 'model code set local')");
        var codeReset = new Command("reset", "Deletes ONLY the code engine rows (embedding.codeModel/codeEngine) — the memory engine is untouched");
        codeReset.Aliases.Add("unset");
        codeReset.Aliases.Add("remove");
        code.Add(codeReset);
        var codeShow = new Command("show", "Shows the configured code corpus model and engine");
        codeShow.Aliases.Add("list");
        code.Add(codeShow);
        model.Add(code);

        var reset = new Command("reset", "Back to default: no engine (FTS5-only search). Never touches the code engine's rows — see 'settings model code reset'.");
        reset.Aliases.Add("unset");
        reset.Aliases.Add("remove");
        model.Add(reset);

        var show = new Command("show", "Shows the configured provider/model/baseUrl/engine, and the code engine rows when set");
        show.Aliases.Add("list");
        model.Add(show);

        model.Add(new Command("threads",
            "ORT intra-op thread cap for local embedding sessions (0 = ORT default, unset = max(1, logicalCores/2)). " +
            "Takes effect on the next server restart — sessions are cached per engine fingerprint.")
        {
            new Argument<string>("n") { HelpName = "n" }
        });

        model.Add(new Command("device",
            "Where local embedding runs: auto (default), gpu, cpu, mlx or coreml (bundled model, Apple Silicon), " +
            "or cuda <path> (CUDA provider library). Unavailable devices fall back to gpu, then cpu. Applies on restart.")
        {
            new Argument<string>("device") { HelpName = string.Join('|', EmbeddingDeviceSetting.Values) },
            new Argument<string?>("path") { HelpName = "path-to-provider-library", Arity = ArgumentArity.ZeroOrOne }
        });

        return model;
    }

    private static Command RetrievalCommand()
    {
        var retrieval = new Command("retrieval", "Retrieval configuration");
        var alpha = new Command("alpha", "Dual-vector fusion alpha")
        {
            new Command("set", "Sets retrieval.structureAlpha (0..1, default 0.5)") { new Argument<string>("alpha") { HelpName = "0..1" } },
            new Command("show", "Shows the current alpha (row value, else 0.5)")
        };
        retrieval.Add(alpha);
        var fusion = new Command("fusion",
            "No-fusion-regression reorder: keeps a result from ranking below where its best single modality put it. OFF by default — 'fusion enable' arms it and starts recording how it differs from the baseline.")
        {
            new Command("enable", "Arms the reorder and its evidence collection (not the default)"),
            new Command("disable", "Back to the baseline fusion (the default)")
        };
        var fusionShow = new Command("show", "Shows whether the reorder is armed, and names the default");
        fusionShow.Aliases.Add("list");
        fusion.Add(fusionShow);
        retrieval.Add(fusion);

        // One set|show pair per retrieval option (SearchParameterSettingsKeys), plus a
        // show-all answering "what does a search run with?" in one call.
        retrieval.Add(RetrievalOptionCommand("rrfk", "Sets retrieval.rrfK (integer >= 1, default 60)",
            "Shows the current retrieval.rrfK (row value, else 60)"));
        retrieval.Add(RetrievalOptionCommand("fts-weight", "Sets retrieval.ftsWeight (integer >= 0, default 1)",
            "Shows the current retrieval.ftsWeight (row value, else 1)"));
        retrieval.Add(RetrievalOptionCommand("vector-weight", "Sets retrieval.vectorWeight (integer >= 0, default 1)",
            "Shows the current retrieval.vectorWeight (row value, else 1)"));
        retrieval.Add(RetrievalOptionCommand("source-lambda", "Sets retrieval.sourceLambda (0..1, default 0.1)",
            "Shows the current retrieval.sourceLambda (row value, else 0.1)"));
        retrieval.Add(RetrievalOptionCommand("consolidation", "Sets retrieval.consolidationThreshold (>= 0, default 0.1)",
            "Shows the current retrieval.consolidationThreshold (row value, else 0.1)"));
        retrieval.Add(RetrievalOptionCommand("doc-formula", "Sets retrieval.docScoreFormula (max|sum, default max)",
            "Shows the current retrieval.docScoreFormula (row value, else max)"));
        retrieval.Add(RetrievalOptionCommand("window", "Sets retrieval.candidateWindow (max3x100|max5x50, default max3x100)",
            "Shows the current retrieval.candidateWindow (row value, else max3x100)"));
        var showAll = new Command("show-all", "Shows every retrieval option with its source (setting or default)");
        showAll.Aliases.Add("list");
        retrieval.Add(showAll);
        return retrieval;
    }

    private static Command RetrievalOptionCommand(string name, string setDescription, string showDescription) =>
        new(name, setDescription)
        {
            new Command("set", setDescription) { new Argument<string>("value") { HelpName = "value" } },
            new Command("show", showDescription)
        };

    private static Command SweepCommand()
    {
        var sweep = new Command("sweep",
            "Background reaper configuration: the kill switch, the cadence and the rating threshold it deletes below. The reaper is ON by default — 'sweep disable' is how you disarm it. Per-entry TTLs are data, set by the update_memory tool, not configured here.")
        {
            new Command("enable", "Arms the background reaper (the default: it deletes expired entries on its cadence)"),
            new Command("disable", "Disarms the background reaper — nothing is deleted until it is enabled again"),
            new Command("interval-hours", "Sets the reaper cadence in hours (1..8760, default 24); applies live, no server restart needed")
                { new Argument<string>("hours") { HelpName = "1..8760" } }
        };
        var threshold = new Command("threshold", "Sweep rating threshold")
        {
            new Command("set", "Sets sweep.threshold (0..1, default 0.3)") { new Argument<string>("threshold") { HelpName = "0..1" } }
        };
        sweep.Add(threshold);
        var show = new Command("show", "Shows the whole policy: enabled, interval hours and threshold (row values, else the defaults)");
        show.Aliases.Add("list");
        sweep.Add(show);
        return sweep;
    }

    private static Command SettingsNoiseCommand()
    {
        var noise = new Command("noise",
            "Pre-write noise rejection: the kill switch for the deterministic Hermes background-process-log filter. Rejection is ON by default — 'noise disable' is how you disarm it. Entries the filter rejected are read via 'noise entries', not here — that reads the noise_entries data table, not settings.")
        {
            new Command("enable", "Arms pre-write noise rejection (the default)"),
            new Command("disable", "Disarms pre-write noise rejection — every write is stored, even ones a policy would otherwise refuse")
        };
        var show = new Command("show", "Shows whether pre-write noise rejection is enabled");
        show.Aliases.Add("list");
        noise.Add(show);
        return noise;
    }

    /// <summary>The noise_entries table is data, not configuration, so summarizing it stays top level.</summary>
    private static Command NoiseCommand() =>
        new("noise", "Rejected-write training data. Rejection is CONFIGURED under 'settings noise'.")
        {
            new Command("entries", "Summarizes noise_entries — the training-data source for a future noise learner")
        };

    private static Command QueryGuardCommand()
    {
        var queryGuard = new Command("queryguard",
            "Read-path query guard: refuses a query that is itself machine output (e.g. a pasted background-process notification) and annotates one that merely contains log-like content. Armed by default — 'queryguard disable' is how you disarm it.")
        {
            new Command("enable", "Arms the read-path query guard (the default)"),
            new Command("disable", "Disarms the read-path query guard — every query runs untouched, even ones a policy would otherwise refuse or annotate")
        };
        var shadow = new Command("shadow",
            "Shadow mode: records what the guard would have done without refusing or annotating anything — measure real traffic before enabling")
        {
            new Command("enable", "Arms shadow mode (off by default)"),
            new Command("disable", "Disarms shadow mode (the default): the guard acts on its verdicts")
        };
        queryGuard.Add(shadow);
        var show = new Command("show", "Shows whether the guard and shadow mode are enabled");
        show.Aliases.Add("list");
        queryGuard.Add(show);
        return queryGuard;
    }

    private static Command SyncCommand()
    {
        var sync = new Command("sync", "Cloud sync configuration");
        var add = new Command("add", "Adds cloud sync");
        var s3 = new Command("s3", "S3-compatible endpoint (credentials are persisted in the settings table, or use --cli for the AWS credential chain)")
        {
            new Argument<string>("url") { HelpName = "url" },
            new Option<string>("--bucket") { Description = "S3 bucket name", HelpName = "name", Required = true },
            new Option<string>("--region") { Description = "S3 region", HelpName = "name" },
            new Option<string>("--object-key") { Description = "S3 object key (default memory-<projectId>.db)", HelpName = "key" },
            new Option<bool>("--cli") { Description = "Use the AWS default credential chain (aws configure / aws sso login); no key prompts" }
        };
        add.Add(s3);
        var azure = new Command("azure", "Azure Blob container (connection string prompted, or --cli with DefaultAzureCredential)")
        {
            new Argument<string>("container") { HelpName = "name" },
            new Option<string>("--object-key") { Description = "Azure blob name (default memory-<projectId>.db)", HelpName = "key" },
            new Option<bool>("--cli") { Description = "Use DefaultAzureCredential (az login); no connection-string prompt" },
            new Option<string>("--account") { Description = "Azure storage account name (required with --cli)", HelpName = "name" }
        };
        add.Add(azure);
        sync.Add(add);
        var remove = new Command("remove", "Back to default: sync off");
        remove.Aliases.Add("reset");
        remove.Aliases.Add("unset");
        sync.Add(remove);
        var show = new Command("show", "Shows the sync configuration (keys redacted)");
        show.Aliases.Add("list");
        sync.Add(show);
        return sync;
    }

    private static Command EncryptionCommand()
    {
        var encryption = new Command("encryption", "Bank encryption source configuration");
        var bitwarden = new Command("bitwarden",
            "Configures Bitwarden Secrets Manager as the bank key source (interactive ids; rekeys the bank)")
        {
            new Option<string>("-t") { Description = "access token for this run only — never persisted; defaults to BWS_ACCESS_TOKEN", HelpName = "token" }
        };
        encryption.Add(bitwarden);
        encryption.Add(new Command("1password",
            "Configures the 1Password CLI (op) as the bank key source (prompts for an op:// secret reference to an SSH Key item; authenticates through the inherited OP_SERVICE_ACCOUNT_TOKEN or the desktop app; rekeys the bank)"));
        var show = new Command("show", "Shows the current encryption source");
        show.Aliases.Add("list");
        encryption.Add(show);
        var unset = new Command("unset", "Returns to the env default (rekeys the bank when AIRACCOON_DB_PASSPHRASE is set)");
        unset.Aliases.Add("reset");
        unset.Aliases.Add("remove");
        encryption.Add(unset);
        encryption.Add(new Command("migrate", "Rekeys a bank still encrypted under the old key derivation"));
        return encryption;
    }

    /// <summary>
    ///     Explicit repair jobs the server runs on its own maintenance cycle. The CLI only asks for
    ///     the job; it never writes the bank.
    /// </summary>
    private static Command RepairCommand() =>
        new("repair",
            "Fixes bank-state drift by asking the server to repair it. chunk-index fixes wrong chunk positions; reingest re-processes files a chunker change made unreproducible; project-ids folds fragment ids into one.")
        {
            new Command("chunk-index",
                "Use this when chunk positions drifted from document order. Reports by default; --apply asks the server to fix them.")
            {
                new Option<bool>("--apply") { Description = "Ask the server to fix the positions on its next maintenance poll (~15s)" }
            },
            new Command("reingest",
                "Use this when a chunker change makes stored chunks unreproducible. Reports by default; --apply asks the server to re-ingest them.")
            {
                new Option<bool>("--apply") { Description = "Ask the server to re-ingest the files on its next maintenance poll (~15s)" }
            },
            new Command("project-ids",
                "Use this when several project ids name the same project. Diagnoses by default; --apply asks the server to fold them.")
            {
                new Option<bool>("--apply") { Description = "Ask the server to fold the ids on its next maintenance poll (~15s)" },
                new Option<bool>("--queue-only") { Description = "With --apply: queue one request and exit without waiting for the run-until-fixed loop to converge" },
                new Option<bool>("--diagnose") { Description = "Show the id clusters without queueing anything (the default)" },
                new Option<string?>("--map")
                    { Description = "JSON alias map override; defaults to <data-root>/project-id-map.json when present, otherwise the empty map plans no folds", HelpName = "path" }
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
                new Command("get", "Prints the one project id registered under a name (exit 18: none, 19: several)")
                {
                    new Option<string>("--name") { Description = "Repository name, matched exactly and case-sensitively", HelpName = "name", Required = true }
                },
                new Command("check", "Prints whether a project id is known, unknown or retired (exit 18 unless known)")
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
            "Shows the bank schema/version, code engine state, and embedding settings without changing the bank. Use this when a bank looks mismatched or a search result feels wrong.");

    /// <summary>
    ///     The bank's error log (ADR-0156): `dump` reads it and `prune` sheds it. A read-only verb that
    ///     also deleted would be a trap, so pruning is its own verb rather than a `--clean` flag.
    /// </summary>
    private static Command LogsCommand()
    {
        var dump = new Command("dump",
            "Prints the bank's error log read-only — each entry with its stack, app version, settings snapshot and the metrics rows sharing its trace id. Never changes the bank; 'logs prune' sheds it.")
        {
            new Option<string?>("--since")
                { Description = "Only entries at or after this point: a span back from now (30m, 24h, 7d) or an instant (2026-12-05T12:00:00Z)", HelpName = "span|instant" },
            new Option<string?>("--until") { Description = "Only entries at or before this point, in the same forms", HelpName = "span|instant" },
            new Option<string?>("--level") { Description = "Only this level: Warning, Error or Critical", HelpName = "level" },
            new Option<string?>("--project-id") { Description = "Only entries recorded for this project", HelpName = "id" },
            new Option<string?>("--trace-id") { Description = "Only entries with this trace id (32 lowercase hex)", HelpName = "hex" },
            new Option<int?>("--limit") { Description = "Most entries to print (1..10000; default 100)", HelpName = "N" }
        };

        return new Command("logs",
            "The bank's error log: 'logs dump' reads it without changing the bank, 'logs prune' rolls the rows past the retention window up and deletes them.")
        {
            dump,
            new Command("prune",
                "Rolls up and deletes the log rows past the retention window, exactly as the server's own reaper does — the same service, so there is one definition of the rule.")
        };
    }

    private static Command ScopeCommand(string description) =>
        new("scope", description)
        {
            new Command("add", "Adds a scope path (normalized absolute, deduped, re-sorted)")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("remove", "Removes a scope path")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("list", "Lists a target's scope allowlist") { new Argument<string>("target") { HelpName = "project-id|*" } }
        };

    private static Command IngestCommand() =>
        new("ingest",
            "Ingestion configuration. The scope allowlist bounds every path the server reads from disk — ingest, add_watch and the file watcher. It is empty by default, so a project ingests nothing until a scope is added.")
        {
            ScopeCommand("Scope allowlist (absolute paths, covers dir + subdirs) — the paths this server may read")
        };

    /// <summary>The project decision graph, read and written only through the server.</summary>
    private static Command DecisionsCommand()
    {
        var register = new Command("register",
            "Registers a task in the project's server order (same as register_decision_task); register it at work start, before its first decision. " +
            "Without --session-id/--request-id the CLI generates them and prints them to stderr before sending; pass them back to retry safely.")
        {
            ProjectIdOption(),
            new Option<string>("--task-id") { Description = "The task's identity", HelpName = "task", Required = true },
            new Option<string>("--title") { Description = "The task's title", HelpName = "text", Required = true },
            new Option<string?>("--source-ref") { Description = "Where the task is tracked (a URI); never fetched", HelpName = "uri" },
            new Option<string?>("--session-id") { Description = "The writing session, for an exact retry", HelpName = "id" },
            new Option<string?>("--request-id") { Description = "The request identity, for an exact retry", HelpName = "id" }
        };

        var record = new Command("record",
            "Records one decision (same as record_decision) under a registered task; an unregistered task is refused. --input names a JSON file holding the record fields " +
            "(title, category, scenario, outcome, reasoning, and optionally status, confidence, maker, alternatives, consequences, sources, validFrom, validUntil). " +
            "Without --session-id/--request-id the CLI generates them and prints them to stderr before sending; pass them back to retry safely.")
        {
            ProjectIdOption(),
            new Option<string>("--task-id") { Description = "The registered task the decision belongs to", HelpName = "task", Required = true },
            new Option<string>("--input") { Description = "A JSON file holding the decision's fields", HelpName = "path", Required = true },
            new Option<string?>("--session-id") { Description = "The writing session, for an exact retry", HelpName = "id" },
            new Option<string?>("--request-id") { Description = "The request identity, for an exact retry", HelpName = "id" }
        };

        var get = new Command("get", "One decision (same as get_decision): its current version, or every version with --history, as JSON (default) or Markdown.")
        {
            new Argument<string>("decision") { Description = "The decision's id" },
            ProjectIdOption(),
            new Option<bool>("--history") { Description = "Include every version, not only the current one" },
            ChoiceOption("--format", "json", "json", "markdown")
        };

        var query = new Command("query",
            "Current decision summaries (same as query_decisions) as JSON: literal --query text matched by full-text search, optionally narrowed to one --category. " +
            "With neither, lists the project's decisions by id.")
        {
            ProjectIdOption(),
            new Option<string?>("--query") { Description = "Literal search text (1-2000 characters)", HelpName = "text" },
            new Option<string?>("--category") { Description = "Only decisions in this category", HelpName = "category" }
        };

        var export = new Command("export",
            "Writes the complete selected snapshot — every decision version, edge history, boundary stubs, referenced tasks and import records — as JSON (default, lossless) or Markdown (for reading). " +
            "Selects the latest task by default. The output is plaintext even for an encrypted bank. Without --output the answer is read in full before printing, but a failure while printing " +
            "(a closed pipe, Ctrl-C) can leave partial output on stdout, so check the exit status. With --output the file is written beside the destination and published only once complete, " +
            "so a nonzero exit leaves the destination untouched; an existing file is refused without --force.")
        {
            ProjectIdOption(),
            ChoiceOption("--format", "json", "json", "markdown"),
            new Option<string?>("--output") { Description = "Publish to this file atomically instead of stdout (owner-only on POSIX)", HelpName = "path" },
            new Option<bool>("--force") { Description = "Replace an existing --output file" }
        };
        AddTaskSelection(export);

        var preview = new Command("preview",
            "A compact, budgeted summary of the selected tasks' decisions and direct links, as plain text (default) or JSON. Selects the latest task by default; " +
            "--all still applies the display limits — only export is complete. Terminal controls in decision text are replaced before printing.")
        {
            ProjectIdOption(),
            ChoiceOption("--format", "text", "text", "json"),
            new Option<int?>("--max-decisions") { Description = "Decisions shown (1-100; server default 20)", HelpName = "N" },
            new Option<int?>("--max-edges") { Description = "Edges shown (0-200; server default 30)", HelpName = "N" },
            new Option<int?>("--max-chars") { Description = "Text budget in Unicode scalar values (1000-50000; server default 12000)", HelpName = "N" }
        };
        AddTaskSelection(preview);

        var import = new Command("import-semantica",
            "One-time import of a Semantica 0.7.0 export_graph JSON file into the project's decision graph, with an operator-written mapping. " +
            "Without --apply it is a dry run: the report goes to stdout, and a clean report prints the exact --apply command on stderr. " +
            "--apply needs --request-id, --source-digest, --mapping-digest and --expected-project-revision from that preview; --session-id defaults to the request id. " +
            "Each file may be at most 10 MiB.")
        {
            ProjectIdOption(),
            new Option<string>("--input") { Description = "The Semantica export_graph JSON file", HelpName = "path", Required = true },
            new Option<string>("--mapping") { Description = "The mapping JSON file", HelpName = "path", Required = true },
            new Option<bool>("--apply") { Description = "Write the import; without it the command only previews" },
            new Option<string?>("--request-id") { Description = "With --apply: the request identity, for an exact retry", HelpName = "id" },
            new Option<string?>("--session-id") { Description = "With --apply: the writing session (default: the request id)", HelpName = "id" },
            new Option<string?>("--source-digest") { Description = "With --apply: the sourceDigest the preview reported", HelpName = "hex" },
            new Option<string?>("--mapping-digest") { Description = "With --apply: the mappingDigest the preview reported", HelpName = "hex" },
            new Option<long?>("--expected-project-revision") { Description = "With --apply: the projectRevision the preview reported", HelpName = "N" }
        };

        return new Command("decisions",
            "The project decision graph through the server (the CLI never opens the bank): register tasks, record, get and query decisions, export complete snapshots, preview compact summaries.")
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
            Description = $"Output format: {string.Join('|', choices)} (default {defaultValue})",
            HelpName = "format",
            DefaultValueFactory = _ => defaultValue
        };
        option.AcceptOnlyFromAmong(choices);
        return option;
    }

    /// <summary>--tasks N, --all and repeated --task-id: at most one of them; none means the server's default (the latest task).</summary>
    private static void AddTaskSelection(Command command)
    {
        var tasks = new Option<int?>("--tasks") { Description = "The latest N registered tasks, not N decisions (1-1000)", HelpName = "N" };
        var all = new Option<bool>("--all") { Description = "Every task in the project" };
        var taskIds = new Option<string[]>("--task-id") { Description = "A named task; repeat for several (up to 100)", HelpName = "task" };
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
            "Registered watches: add, remove, live status and the raw registration list. Watching is CONFIGURED under 'settings watch' (enable) and 'settings ingest scope' (allowlist); 'watch add' and the add_watch MCP tool register through the same server-side checks.")
        {
            new Command("add",
                    "Registers a file or directory to be mirrored into the project's memory (same checks and result as add_watch). Watching must be enabled and the path inside the ingest scope; a path inside an existing watch is refused, a broader one prunes the watches it contains.")
                { new Argument<string>("project-id") { HelpName = "project-id" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("remove", "Stops watching a path and removes its registration (same as remove_watch); removing a path that is not watched is a no-op.")
                { new Argument<string>("project-id") { HelpName = "project-id" }, new Argument<string>("path") { HelpName = "path" } },
            new Command("status",
                    "Shows each registered watch's live state (scanning/healthy/retrying/stopped), last sync and last error (same as get_watch_status); without a project id, every project's watches.")
                { new Argument<string?>("project-id") { HelpName = "project-id", Arity = ArgumentArity.ZeroOrOne } },
            new Command("registered",
                    "Lists every REGISTERED watch (project, path, registered at, last change) from the watches table. Use 'watch status' for live state (scanning/healthy/…).")
                { new Argument<string?>("project-id") { HelpName = "project-id", Arity = ArgumentArity.ZeroOrOne } }
        };

    private static Command SettingsWatchCommand()
    {
        var watch = new Command("watch",
            "Watch configuration: enable/disable and concurrency per target. This node CONFIGURES watching — it does not register watches; use 'watch add' to register and 'watch registered' to list registrations.")
        {
            new Command("enable", "Enables or disables watching for a target (configuration only — does not register a watch; use 'watch add' or add_watch to register)")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<bool>("enabled") { HelpName = "true|false", Arity = ArgumentArity.ExactlyOne } },
            new Command("disable", "Alias for enable … false")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<bool>("enabled") { HelpName = "true|false", Arity = ArgumentArity.ExactlyOne } },
            new Command("concurrency", "Sets the watcher concurrency (1..16, default 4)")
                { new Argument<string>("target") { HelpName = "project-id|*" }, new Argument<int>("value") { HelpName = "1..16" } },
            new Command("remove", "Removes all watch config rows for a target") { new Argument<string>("target") { HelpName = "project-id|*" } }
        };
        var list = new Command("list", "Lists each target's watch CONFIGURATION (enabled, concurrency, scope) — not registered watches; use 'watch registered' for those");
        list.Aliases.Add("show");
        watch.Add(list);
        return watch;
    }

    /// <summary>`share candidates list|reject`: the operator's review of the propose tier, served by the running server.</summary>
    private static Command ShareCommand()
    {
        var list = new Command("list",
            "Lists the propose tier: sharing candidates waiting for review, ranked by score. Values are previews unless --full is given.")
        {
            new Option<string?>("--project-id") { Description = "The project whose queue to list; omit with --all-projects", HelpName = "id" },
            new Option<int>("--limit") { Description = "Maximum rows (default 50)", HelpName = "n", DefaultValueFactory = _ => 50 },
            new Option<bool>("--full") { Description = "Prints each candidate's full value instead of a preview" },
            new Option<bool>("--all-projects") { Description = "Lists every project's queue; required when --project-id is omitted" }
        };
        var reject = new Command("reject",
            "Removes candidates from the propose tier without sharing them. Without --hash it clears the project's whole queue. An unknown hash rejects nothing.")
        {
            new Option<string>("--project-id") { Description = "The project whose queue to change", HelpName = "id", Required = true },
            new Option<string?>("--hash") { Description = "The candidate to reject; omit to clear the whole queue", HelpName = "hash" }
        };
        return new Command("share", "Shared-tier operations, through the running server")
        {
            new Command("candidates", "The propose tier: candidates that the extraction pass or share_memory queued for review") { list, reject }
        };
    }

    /// <summary>`extract prune` deletes promotion_queue rows (ADR-0023), so it is an operation.</summary>
    private static Command ExtractCommand() =>
        new("extract", "Shared-extraction operations. The service is CONFIGURED under 'settings extract'.")
        {
            new Command("prune",
                    "Reports promotion_queue rows whose backing entry is gone. Reports per-project counts by default; --apply removes them. Idempotent.")
                { new Option<bool>("--apply") { Description = "Removes the orphaned rows instead of only reporting them" } }
        };

    private static Command SettingsExtractCommand()
    {
        var extract = new Command("extract",
            "Background shared-extraction configuration: enables or disables the hosted service that periodically checks each project's committed memories and extracts the shared-worthy ones, and sets its mode (propose logs candidates; promote shares them).")
        {
            new Command("enable", "Enables or disables the background shared-extraction service (disabled by default; promote mode shares data between projects)")
                { new Argument<bool>("enabled") { HelpName = "true|false" } },
            new Command("mode", "Sets the extraction mode: propose (default, logs ranked candidates) or promote (shares the top candidates into the shared tier)")
                { new Argument<string>("mode") { HelpName = "propose|promote" } },
            new Command("interval", "Sets the extraction pass interval in minutes (positive integer; default 30)")
                { new Argument<string>("minutes") { HelpName = "minutes" } },
            new Command("capacity", "Sets the propose-tier queue capacity (positive integer; default 1000) — the total queued candidates across projects, split into per-project reservations")
                { new Argument<string>("capacity") { HelpName = "capacity" } },
            new Command("auto-promote-threshold",
                    "Sets the score-gated auto-promote threshold (0..4, e.g. 3.5) or 'off' (default): in promote mode, queued candidates scoring at or above share automatically and nothing below is queued")
                { new Argument<string>("threshold") { HelpName = "score|off" } },
            new Command("exclude", "Excludes source_file prefixes from shared-extraction candidacy (extract.exclude.prefixes; e.g. 'scratch/' keeps agent scratch files out of the shared tier)")
            {
                new Command("add", "Adds a source_file prefix to the exclusion list (deduped)")
                    { new Argument<string>("prefix") { HelpName = "prefix" } },
                new Command("remove", "Removes a source_file prefix from the exclusion list")
                    { new Argument<string>("prefix") { HelpName = "prefix" } },
                new Command("list", "Lists the excluded source_file prefixes")
            }
        };
        var list = new Command("list", "Shows the extraction configuration (enabled, mode, interval minutes)");
        list.Aliases.Add("show");
        extract.Add(list);
        return extract;
    }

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

    private static Command MaintenanceCommand()
    {
        var maintenance = new Command("maintenance",
            "Bank maintenance configuration (CLI-only channel): the checkpoint interval bounds the WAL — every process runs wal_checkpoint(TRUNCATE) at startup and shutdown, and the periodic timer on this cadence — the vacuum interval sets how often VACUUM + ANALYZE run (per-process clock; short-lived processes never vacuum) — and the embed rows-per-run cap bounds how many pending rows one embed-drain pass takes, for both corpora. Each verb's help names the settings key it writes.")
        {
            new Command("interval", "Sets the WAL checkpoint interval in minutes (positive integer; default 60)")
                { new Argument<string>("minutes") { HelpName = "minutes" } },
            new Command("vacuum-interval", "Sets the VACUUM + ANALYZE interval in days (positive integer; default 7)")
                { new Argument<string>("days") { HelpName = "days" } },
            new Command("embed-rows-per-run",
                    $"Sets the embed drain's rows-per-signal, for both corpora (integer between {BankMaintenanceConfigKeys.MinEmbedRowsPerRun} and {BankMaintenanceConfigKeys.MaxEmbedRowsPerRun}; default {BankMaintenanceConfigKeys.DefaultEmbedRowsPerRun}) — writes the settings key {BankMaintenanceConfigKeys.EmbedRowsPerRunGlobal}, read the value back with 'settings maintenance list' — takes effect on the drain's next pass, no restart")
                { new Argument<string>("rows") { HelpName = "rows" } }
        };
        var list = new Command("list", "Shows the bank maintenance configuration (checkpoint interval, vacuum interval, embed rows per run)");
        list.Aliases.Add("show");
        maintenance.Add(list);
        return maintenance;
    }

    private static Command PerformanceCommand()
    {
        var performance = new Command("performance",
            "Metrics subsystem configuration (CLI-only channel): buffer capacity and flush interval tune the background writer, hot-table retention tunes the reaper. Each takes effect on a different cadence — buffer capacity on the next server restart, flush interval on the next flush tick, retention on the next maintenance pass — every command below states its own.")
        {
            new Command("buffer-capacity",
                    $"Sets the measurement buffer capacity (positive integer, max {MetricsConfigKeys.MaxBufferCapacity}; default {MetricsConfigKeys.DefaultBufferCapacity}) — takes effect on the next server restart")
                { new Argument<string>("capacity") { HelpName = "capacity" } },
            new Command("flush-interval",
                    $"Sets the metrics flush interval in seconds (positive integer; default {MetricsConfigKeys.DefaultFlushIntervalSeconds}) — takes effect on the next flush tick")
                { new Argument<string>("seconds") { HelpName = "seconds" } },
            new Command("retention",
                    $"Sets the hot metrics-table retention in days (positive integer, max {MetricsConfigKeys.MaxRetentionDays}; default {MetricsConfigKeys.DefaultRetentionDays}) — takes effect on the next maintenance pass")
                { new Argument<string>("days") { HelpName = "days" } }
        };
        var list = new Command("list", "Shows the metrics subsystem configuration (buffer capacity, flush interval, retention)");
        list.Aliases.Add("show");
        performance.Add(list);
        return performance;
    }

    private static Command ServeCommand()
    {
        var serve = new Command("serve",
            $"Serves the MCP endpoint over HTTP (always HTTP). Background it: {ToolName.Command} serve > serve.log 2>&1 &. The `serve observability` verb prints a ready-to-run monitoring command for the running server")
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
            Description =
                "What to print: counters (a dotnet-counters command naming every exported counter), trace (a dotnet-trace command naming every activity source), otlp (the OTLP endpoint the server exports to), pid (the server's process id)"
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
            "Prints a ready-to-run monitoring command for the live server, with its PID filled in: counters (dotnet-counters), trace (dotnet-trace), otlp (the OTLP endpoint), pid (the process id)")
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
