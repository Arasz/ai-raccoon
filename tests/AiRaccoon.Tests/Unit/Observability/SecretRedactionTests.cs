using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Sync;
using AiRaccoon.Infrastructure.Observability;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Observability;

[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class SecretRedactionTests
{
    [Fact]
    public void ValuesIn_KeepsOnlyNonBlankSecretValues_LongestFirst()
    {
        var values = SecretRedaction.GetSecrets(
        [
            new SettingEntry(EmbeddingSettingsKeys.ApiKey, "abc"),
            new SettingEntry(SyncSettingsKeys.SecretKey, "abcdef"),
            new SettingEntry(SyncSettingsKeys.AccessKey, "  "),
            new SettingEntry("logs.max-rows.global", "50000")
        ]);

        values.ShouldBe(["abcdef", "abc"]);
    }

    [Fact]
    public void Scrub_ReplacesEveryOccurrence_AndTheLongerSecretWins()
    {
        "abcdef then abc then abc".RedactSecrets(["abcdef", "abc"])
            .ShouldBe("[redacted] then [redacted] then [redacted]");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Scrub_LeavesNothingAsNothing(string? text)
    {
        text.RedactSecrets(["abc"]).ShouldBe(text);
    }
}
