using AiRaccoon.Decisions.Client;
using AiRaccoon.Hosting.Node;
using AiRaccoon.Infrastructure.Observability;
using AiRaccoon.Infrastructure.Encryption;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sqlite.Encryption;
using AiRaccoon.Infrastructure.Sqlite.Encryption.Providers;
using AiRaccoon.Settings;
using AiRaccoon.Sharing;

namespace AiRaccoon.Setup.Cli.Commands;

public static class CommandsRegistration
{
    extension(IServiceCollection serviceCollection)
    {
        public void RegisterCommands()
        {
            serviceCollection.AddSingleton<ExtractCommands>();
            serviceCollection.AddSingleton<SettingsCommands>();
            serviceCollection.AddSingleton<SyncCommands>();
            serviceCollection.AddSingleton<WatchCommands>();
            serviceCollection.AddSingleton<WatchRegistrationCommands>();
            // The `encryption` graph never binds the server store (CliWriteOptOuts); BindCliToServer overrides this everywhere else.
            serviceCollection.AddSingleton<IWatchControl, DirectGraphWatchControl>();
            serviceCollection.AddSingleton<IDecisionClient, DirectGraphDecisionClient>();
            serviceCollection.AddSingleton<IPromotionCandidates, DirectGraphPromotionCandidates>();
            serviceCollection.AddSingleton<DecisionCommands>();
            serviceCollection.AddSingleton<ShareCommands>();
            serviceCollection.AddSingleton<EncryptionCommands>();
            serviceCollection.AddSingleton<ExtractCommands>();
            serviceCollection.AddSingleton<MaintenanceCommands>();
            serviceCollection.AddSingleton<PerformanceCommands>();
            serviceCollection.AddSingleton<ServeCommands>();
            serviceCollection.AddSingleton<NoiseEntriesCommands>();
            serviceCollection.AddSingleton<ChunkIndexRepairCommands>();
            serviceCollection.AddSingleton<ReingestRepairCommands>();
            serviceCollection.AddSingleton<ProjectIdsRepairCommands>();
            serviceCollection.AddSingleton<DoctorCommands>();
            // `logs prune` is a CLI writer (ADR-0075 amendment, ADR-0156): it calls the same
            // LogRetentionService the server's reaper calls, so the retention rule has one definition.
            serviceCollection.AddSingleton<ILogRetentionService, LogRetentionService>();
            serviceCollection.AddSingleton<ISecretValuesReader, SecretValuesReader>();
            serviceCollection.AddSingleton<LogCommands>();
            serviceCollection.AddSingleton<ProjectIdCommands>();
            serviceCollection.AddSingleton(sp => new EncryptionCommands(
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                new CliSecretManager(CliSecretTool.Bitwarden),
                new CliSecretManager(CliSecretTool.OnePassword),
                sp.GetServices<IEncryptionKeyProvider>().OfType<EnvEncryptionKeyProvider>().Single(),
                sp.GetRequiredService<IEncryptionSourceSidecar>(),
                sp.GetRequiredService<ILogger<EncryptionCommands>>()));
            serviceCollection.AddSingleton<ConfigCommands>();
            serviceCollection.AddSingleton<ModelDownloadCommands>();
            serviceCollection.RegisterNodeServices();
        }
    }
}
