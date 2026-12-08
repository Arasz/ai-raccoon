using AiRaccoon.Core.Setup;
using AiRaccoon.Infrastructure.Embedding;

namespace AiRaccoon.Setup.Models;

/// <summary>
///     Best-effort startup check for the bundled ONNX model (FR-NM-3; see
///     docs/work/records/wip/features-native-memory/native-memory.feature): warns on stderr, never fails the boot.
/// </summary>
public sealed partial class EmbeddingAvailability(ILogger<EmbeddingAvailability> logger, IBundledModel bundledModel) : IEmbeddingAvailability
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Runs the ensure delegate under a 30 s bound and writes a warning when assets are unavailable; never throws.</summary>
    public async Task EnsureEmbeddingAvailabilityAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Timeout);
        try
        {
            var result = await bundledModel.EnsureAsync(cts.Token);
            if (!result.AllPresent)
            {
                Log.BundledEmbedingModuleUnavailable(logger, string.Join("; ", result.Errors), ToolName.Command);
            }
        }
        catch (Exception ex)
        {
            Log.BundledEmbedingModuleCheckFailed(logger, ex, ToolName.Command);
        }
    }

    public static partial class Log
    {
        [LoggerMessage(EventId = 40, Level = LogLevel.Warning, Message = "Bundled embedding model unavailable ({Errors}); run '{Command} model embedding set local' to restore it")]
        public static partial void BundledEmbedingModuleUnavailable(ILogger logger, string errors, string command);

        [LoggerMessage(EventId = 41, Level = LogLevel.Error, Message = "Bundled embedding model check failed; run '{Command} model embedding set local' to restore it")]
        public static partial void BundledEmbedingModuleCheckFailed(ILogger logger, Exception exception, string command);
    }
}
