using AiRaccoon.Core.Memory;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Settings;

namespace AiRaccoon.Setup.Cli.Commands;

/// <summary>
///     One-shot config commands (the single runtime config channel): each verb opens the bank
///     through the given store, applies settings-table writes, and returns the exit code.
///     User-run commands get no access-tier checks; errors go to stderr, results to stdout.
/// </summary>
internal sealed class ConfigCommands(
    IMemoryStore store,
    IModelMigrationStore modelMigrations,
    ICodeEngineStore codeEngine,
    SettingsCommands settings,
    SyncCommands sync,
    WatchCommands watch,
    EncryptionCommands encryptionCommands,
    ExtractCommands extract,
    MaintenanceCommands maintenance,
    PerformanceCommands performance,
    ServeCommands serve,
    NoiseEntriesCommands noiseEntries,
    ChunkIndexRepairCommands chunkIndexRepair,
    ReingestRepairCommands reingestRepair,
    ProjectIdsRepairCommands projectIdsRepair,
    DoctorCommands doctor,
    ModelDownloadCommands modelDownload,
    ProjectIdCommands projectIds,
    WatchRegistrationCommands watchRegistrations,
    DecisionCommands decisions,
    ShareCommands share,
    LogCommands logs)
{
    public async Task<int> RunAsync(CliInput cliInput,
        StandardStreams streams,
        CancellationToken ctx)
    {
        var commandPath = cliInput.CommandPath;
        var parsedCliArgs = cliInput.ParsedCliArgs;

        try
        {
            return commandPath switch
            {
                // settings security: the two server-enforced refusals (ADR-0167)
                ["settings", "security", "access", "default", "set"] => await settings.AccessDefaultSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "security", "access", "default", "list"] => await settings.AccessDefaultShowAsync(store, streams, ctx),
                ["settings", "security", "access", "set"] => await settings.AccessSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "security", "access", "unset"] => await settings.AccessUnsetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "security", "access", "list"] => await settings.AccessListAsync(store, streams, ctx),
                ["settings", "security", "scope", "add"] => await watch.ScopeAddAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "security", "scope", "remove"] => await watch.ScopeRemoveAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "security", "scope", "list"] => await watch.ScopeListAsync(parsedCliArgs, store, streams, ctx),
                // top-level operations: selecting an engine rewrites rows, so it is not a settings write (ADR-0076)
                ["model", "embedding", "set", "local"] => await settings.ModelSetLocalAsync(parsedCliArgs, store, modelMigrations, streams, ctx),
                ["model", "embedding", "set", "openai"] => await settings.ModelSetOpenAiAsync(parsedCliArgs, store, modelMigrations, streams, ctx),
                ["model", "code", "set", "local"] => await settings.ModelSetCodeLocalAsync(parsedCliArgs, codeEngine, streams, ctx),
                ["model", "code", "set", "default"] => await ModelSetCodeDefaultAsync(cliInput, streams, ctx),
                ["model", "download"] => await modelDownload.RunAsync(parsedCliArgs, cliInput.Options.DataRoot, streams, ctx),
                ["settings", "model", "embedding", "reset"] => await settings.ModelResetAsync(store, streams, ctx),
                ["settings", "model", "code", "reset"] => await settings.ModelCodeResetAsync(store, streams, ctx),
                ["settings", "model", "list"] => await settings.ModelShowAsync(store, streams, ctx),
                ["settings", "model", "threads"] => await settings.ModelThreadsSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "model", "device"] => await settings.ModelDeviceSetAsync(parsedCliArgs, store, streams, ctx),
                // settings search: one parameter per command, plus the two read-path switches
                ["settings", "search", "alpha"] => await settings.RetrievalAlphaSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "fusion", "enable"] => await settings.RetrievalFusionSetAsync(true, store, streams, ctx),
                ["settings", "search", "fusion", "disable"] => await settings.RetrievalFusionSetAsync(false, store, streams, ctx),
                ["settings", "search", "fusion", "list"] => await settings.RetrievalFusionShowAsync(store, streams, ctx),
                ["settings", "search", "rrfk"] => await settings.RetrievalRrfKSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "fts-weight"] => await settings.RetrievalFtsWeightSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "vector-weight"] => await settings.RetrievalVectorWeightSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "source-lambda"] => await settings.RetrievalSourceLambdaSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "consolidation"] => await settings.RetrievalConsolidationSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "doc-formula"] => await settings.RetrievalDocFormulaSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "window"] => await settings.RetrievalWindowSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "search", "list"] => await settings.RetrievalShowAllAsync(store, streams, ctx),
                ["settings", "search", "guard", "enable"] => await settings.QueryGuardEnabledSetAsync(true, store, streams, ctx),
                ["settings", "search", "guard", "disable"] => await settings.QueryGuardEnabledSetAsync(false, store, streams, ctx),
                ["settings", "search", "guard", "shadow", "enable"] => await settings.QueryGuardShadowSetAsync(true, store, streams, ctx),
                ["settings", "search", "guard", "shadow", "disable"] => await settings.QueryGuardShadowSetAsync(false, store, streams, ctx),
                ["settings", "search", "guard", "list"] => await settings.QueryGuardShowAsync(store, streams, ctx),
                ["settings", "sync", "add", "s3"] => await sync.AddS3Async(parsedCliArgs, store, streams, ctx),
                ["settings", "sync", "add", "azure"] => await sync.AddAzureAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "sync", "remove"] => await sync.RemoveAsync(store, streams, ctx),
                ["settings", "sync", "list"] => await sync.ShowAsync(store, streams, ctx),
                ["settings", "watch", "enable"] or ["settings", "watch", "disable"] => await watch.SetEnabledAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "watch", "concurrency"] => await watch.ConcurrencyAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "watch", "list"] => await watch.ListAsync(store, streams, ctx),
                ["settings", "watch", "remove"] => await watch.RemoveAsync(parsedCliArgs, store, streams, ctx),
                // settings maintenance: store, the memory extraction service, the reaper and the noise filter
                ["settings", "maintenance", "store", "interval"] => await maintenance.SetCheckpointIntervalAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "store", "vacuum-interval"] => await maintenance.SetVacuumIntervalAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "store", "embed-rows-per-run"] => await maintenance.SetEmbedRowsPerRunAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "store", "list"] => await maintenance.ListAsync(store, streams, ctx),
                ["settings", "maintenance", "memory", "enable"] => await extract.SetEnabledAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "mode"] => await extract.SetModeAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "interval"] => await extract.SetIntervalAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "capacity"] => await extract.SetCapacityAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "auto-promote-threshold"] => await extract.SetAutoPromoteThresholdAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "exclude", "add"] => await extract.ExcludeAddAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "exclude", "remove"] => await extract.ExcludeRemoveAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "memory", "exclude", "list"] => await extract.ExcludeListAsync(store, streams, ctx),
                ["settings", "maintenance", "memory", "list"] => await extract.ListAsync(store, streams, ctx),
                ["settings", "maintenance", "sweep", "enable"] => await settings.SweepEnabledSetAsync(true, store, streams, ctx),
                ["settings", "maintenance", "sweep", "disable"] => await settings.SweepEnabledSetAsync(false, store, streams, ctx),
                ["settings", "maintenance", "sweep", "interval-hours"] => await settings.SweepIntervalHoursSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "sweep", "threshold"] => await settings.SweepThresholdSetAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "maintenance", "sweep", "list"] => await settings.SweepShowAsync(store, streams, ctx),
                ["settings", "maintenance", "noise", "enable"] => await settings.NoiseEnabledSetAsync(true, store, streams, ctx),
                ["settings", "maintenance", "noise", "disable"] => await settings.NoiseEnabledSetAsync(false, store, streams, ctx),
                ["settings", "maintenance", "noise", "list"] => await settings.NoiseShowAsync(store, streams, ctx),
                ["settings", "metrics", "buffer-capacity"] => await performance.SetBufferCapacityAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "metrics", "flush-interval"] => await performance.SetFlushIntervalAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "metrics", "retention"] => await performance.SetRetentionDaysAsync(parsedCliArgs, store, streams, ctx),
                ["settings", "metrics", "list"] => await performance.ListAsync(store, streams, ctx),
                // data reads and operations stay top level (ADR-0076)
                ["noise", "entries"] => await noiseEntries.SummarizeAsync(streams, ctx),
                ["watch", "registered"] => await watch.RegisteredAsync(parsedCliArgs, streams, ctx),
                ["watch", "add"] => await watchRegistrations.AddAsync(parsedCliArgs, streams, ctx),
                ["watch", "remove"] => await watchRegistrations.RemoveAsync(parsedCliArgs, streams, ctx),
                ["watch", "status"] => await watchRegistrations.StatusAsync(parsedCliArgs, streams, ctx),
                ["extract", "prune"] => await extract.PruneAsync(parsedCliArgs, streams, ctx),
                ["share", "candidates", "list"] => await share.ListCandidatesAsync(parsedCliArgs, streams, ctx),
                ["share", "candidates", "reject"] => await share.RejectCandidatesAsync(parsedCliArgs, streams, ctx),
                ["repair", "chunk-index"] => await chunkIndexRepair.RunAsync(parsedCliArgs, streams, ctx),
                ["repair", "reingest"] => await reingestRepair.RunAsync(parsedCliArgs, streams, ctx),
                ["repair", "project-ids"] => await projectIdsRepair.RunAsync(parsedCliArgs, cliInput.Options.DataRoot, streams, ctx),
                ["encryption", "bitwarden"] => await encryptionCommands.BitwardenAsync(parsedCliArgs, store, streams, ctx),
                ["encryption", "1password"] => await encryptionCommands.OnePasswordAsync(store, streams, ctx),
                ["encryption", "list"] => await encryptionCommands.ShowAsync(store, streams, ctx),
                ["encryption", "unset"] => await encryptionCommands.UnsetAsync(store, streams, ctx),
                ["encryption", "migrate"] => await encryptionCommands.MigrateAsync(streams, ctx),
                ["serve", "observability"] => await serve.Observability(cliInput, streams, ctx),
                ["serve"] => await serve.StartNode(cliInput, streams, ctx),
                ["doctor"] => await doctor.RunAsync(streams, ctx),
                ["logs", "dump"] => await logs.DumpAsync(parsedCliArgs, streams, ctx),
                ["logs", "prune"] => await logs.PruneAsync(streams, ctx),
                ["project", "id", "register"] => await projectIds.RegisterAsync(parsedCliArgs, streams, ctx),
                ["project", "id", "get"] => await projectIds.GetAsync(parsedCliArgs, streams, ctx),
                ["project", "id", "check"] => await projectIds.CheckAsync(parsedCliArgs, streams, ctx),
                ["decisions", "task", "register"] => await decisions.RegisterTaskAsync(parsedCliArgs, streams, ctx),
                ["decisions", "record"] => await decisions.RecordAsync(parsedCliArgs, streams, ctx),
                ["decisions", "get"] => await decisions.GetAsync(parsedCliArgs, streams, ctx),
                ["decisions", "query"] => await decisions.QueryAsync(parsedCliArgs, streams, ctx),
                ["decisions", "export"] => await decisions.ExportAsync(parsedCliArgs, streams, ctx),
                ["decisions", "preview"] => await decisions.PreviewAsync(parsedCliArgs, streams, ctx),
                ["decisions", "import-semantica"] => await decisions.ImportSemanticaAsync(parsedCliArgs, streams, ctx),
                _ => throw new UnhandledCommandException($"unhandled command: {string.Join(' ', commandPath)}")
            };
        }
        catch (SettingsServerRefusedException ex)
        {
            // The exception message already carries the "ai-raccoon: " prefix (ServerSettingsStore),
            // so it goes to stderr unreformatted rather than through CliFailureFormatting, which
            // would double it.
            await streams.WriteErrorLineAsync(ex.Message);
            return ErrorCode.Server.RequestTokenRefused;
        }
        catch (SettingsServerUnavailableException ex)
        {
            await streams.WriteErrorLineAsync(ex.Message);
            return ex.Code;
        }
        catch (SettingsServerErrorException ex)
        {
            // Same unprefixed-message rule as the two exceptions above: ServerSettingsStore already
            // stamped "ai-raccoon: ", so this goes to stderr as-is rather than through
            // CliFailureFormatting, which would double it.
            await streams.WriteErrorLineAsync(ex.Message);
            return ErrorCode.Internal.ServerError;
        }
        catch (ProjectRefusedException ex)
        {
            // The server's 409 body already carries the "ai-raccoon: " prefix and the reason.
            await streams.WriteErrorLineAsync(ex.Message);
            return ErrorCode.Usage.ProjectUnknown;
        }
        catch (BankMissingException ex)
        {
            // F39: the guard already names the resolved path and the remedy; unprefixed like the
            // three settings exceptions above.
            await streams.WriteErrorLineAsync(ex.Message);
            return ErrorCode.Bank.NoBank;
        }
        catch (OperationCanceledException) when (ctx.IsCancellationRequested)
        {
            // F37 / ruling K4: Ctrl-C is a cancellation, not a bad argument. The filtered shape
            // matches the 14 sibling catches; only the caller's own token earns 130, so an
            // OperationCanceledException raised with a live token (a timeout) takes the catch-all below.
            await streams.WriteErrorLineAsync(
                "ai-raccoon: cancelled before it finished; the command changed nothing");
            return ErrorCode.Ok.Sigc;
        }
        catch (Exception ex)
        {
            await streams.WriteErrorLineAsync(CliFailureFormatting.Format(ex, cliInput.ServerConfig.Options.DataRoot));
            return CliFailureErrorCode.For(ex);
        }
    }

    /// <summary>The F39 guard runs first, so a mistyped root gets NoBank rather than a new bank.</summary>
    private async Task<int> ModelSetCodeDefaultAsync(CliInput cliInput, StandardStreams streams, CancellationToken ctx)
    {
        BankPresenceGuard.EnsureExists(cliInput.ServerConfig.Options);
        return await settings.ModelSetCodeDefaultAsync(codeEngine, streams, ctx);
    }
}

/// <summary>A parsed command path has no dispatch arm: the command tree and the dispatcher disagree.</summary>
internal sealed class UnhandledCommandException(string message) : Exception(message);
