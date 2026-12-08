using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Infrastructure.Embedding;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Embedding;

/// <summary>
///     EmbeddingService behavior: the local engine runs the bundled ONNX model in-process
///     (dim 384, mean-pool + L2-normalize), a custom model path overrides it, and an
///     OpenAI-compatible provider routes through its base URL.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
public sealed class EmbeddingServiceTests : IAsyncLifetime
{
    private FakeEmbeddingEndpoint? _openAi;

    public async ValueTask InitializeAsync()
    {
        await TestData.CreateBundledModel().EnsureAsync(TestContext.Current.CancellationToken);
        _openAi = await FakeEmbeddingEndpoint.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_openAi is not null)
        {
            await _openAi.DisposeAsync();
        }
    }

    [RetryFact]
    public async Task Local_EmbedsTextInProcess_With384Dims_UnitNorm()
    {
        using var generator = TestData.CreateEmbeddingService().CreateGenerator(
            new EmbeddingSettings("local", null, null, null));

        var result = await generator.GenerateAsync(["the quick brown fox jumps over the lazy dog"],
            cancellationToken: TestContext.Current.CancellationToken);

        var vector = result[0].Vector;
        vector.Length.ShouldBe(384);
        var norm = Math.Sqrt(vector.ToArray().Sum(v => (double)v * v));
        norm.ShouldBe(1.0, 1e-3);
    }

    [RetryFact]
    public async Task Local_SimilarSentences_AreCloserThanUnrelatedOnes()
    {
        using var generator = TestData.CreateEmbeddingService().CreateGenerator(
            new EmbeddingSettings("local", null, null, null));

        var result = await generator.GenerateAsync(
            [
                "SQLite stores project knowledge for agents", "SQLite stores project knowledge for agents",
                "the weather in Paris is sunny today"
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        var same = TestData.Cosine(result[0].Vector, result[1].Vector);
        var unrelated = TestData.Cosine(result[0].Vector, result[2].Vector);
        same.ShouldBeGreaterThan(unrelated);
        same.ShouldBeGreaterThan(0.99);
    }

    [RetryFact]
    public async Task Local_CustomModelPath_OverridesTheBundledModel()
    {
        // A custom model path overrides the bundled copy — FR-NM-3 scenario 2
        // (docs/work/records/wip/features-native-memory/native-memory.feature).
        var custom = Path.Combine(Path.GetTempPath(), "ai-raccoon-custom-model",
            Guid.NewGuid().ToString("N"), TestData.MiniLmModelFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(custom)!);
        File.Copy(TestData.MiniLmModelPath(), custom);

        try
        {
            using var generator = TestData.CreateEmbeddingService().CreateGenerator(
                new EmbeddingSettings("local", custom, null, null));

            var result = await generator.GenerateAsync(["custom path embedding"],
                cancellationToken: TestContext.Current.CancellationToken);

            result[0].Vector.Length.ShouldBe(384);
        }
        finally
        {
            TestData.DeleteTempRoot(Path.GetDirectoryName(custom)!);
        }
    }

    [RetryFact]
    public async Task OpenAi_RoutesThroughBaseUrl_WithModelAndApiKey()
    {
        using var generator = TestData.CreateEmbeddingService().CreateGenerator(
            new EmbeddingSettings("openai", "nomic-embed-text", _openAi!.BaseUrl,
                "test-key-123"));

        var result = await generator.GenerateAsync(["routed through the fake endpoint"],
            cancellationToken: TestContext.Current.CancellationToken);

        var request = _openAi.Requests.ShouldHaveSingleItem();
        request.Model.ShouldBe("nomic-embed-text");
        request.Inputs.ShouldBe(["routed through the fake endpoint"]);
        request.Authorization.ShouldBe("Bearer test-key-123");
        result[0].Vector.Length.ShouldBe(384);
        result[0].Vector.Span[0].ShouldBe(FakeEmbeddingEndpoint.VectorFor("routed through the fake endpoint")[0]);
    }

    [RetryFact]
    public void OpenAi_WithoutApiKey_Throws()
    {
        var service = TestData.CreateEmbeddingService();

        Should.Throw<InvalidOperationException>(() => service.CreateGenerator(
            new EmbeddingSettings("openai", "nomic-embed-text", _openAi!.BaseUrl, null)));
    }

    [RetryFact]
    public void EngineFingerprint_LocalWithoutModel_IsBundled() => TestData.CreateEmbeddingService().EngineFingerprint("local", null, null).ShouldStartWith("local:bundled#");

    [RetryFact]
    public void EngineFingerprint_LocalWithModelPath_NamesThePath() => TestData.CreateEmbeddingService().EngineFingerprint("local", "/models/custom.onnx", null).ShouldBe("local:/models/custom.onnx");

    [RetryFact]
    public void EngineFingerprint_OpenAi_NamesModelAndEndpoint() =>
        TestData.CreateEmbeddingService().EngineFingerprint("openai", "nomic-embed-text", "http://localhost:11434")
            .ShouldBe("openai:nomic-embed-text@http://localhost:11434");

    [RetryFact]
    public void EngineFingerprint_OpenAiWithoutBaseUrl_FallsBackToDefaultEndpoint() =>
        TestData.CreateEmbeddingService().EngineFingerprint("openai", "text-embedding-3-small", null)
            .ShouldBe("openai:text-embedding-3-small@https://api.openai.com/v1");
}
