using AiRaccoon.Core.Setup;
namespace AiRaccoon.Core.Memory;

/// <summary>
///     The memory embedding engine's setup command and its no-API-key remedy. Every surface that
///     can notice the memory engine is missing or unkeyed — `doctor`, the availability warnings,
///     the runtime failure path — quotes these verbatim rather than spelling a command of its own.
/// </summary>
public static class EmbeddingEngineSetup
{
    /// <summary>Installs the bundled default local engine (`model embedding set local`, ADR-0076); the memory twin of CodeEngineSetup.DefaultModelCommand.</summary>
    public static readonly string DefaultModelCommand = $"{ToolName.Command} model embedding set local";

    /// <summary>The em-dash clause `doctor` appends when a remote provider has no API key — verbatim from SettingsCommands.ModelSetOpenAiAsync's warning.</summary>
    public static readonly string NoApiKeyRemedy =
        $"no API key set; run '{ToolName.Command} model embedding set openai <model> --api-key <key>' or embeddings will fail";
}
