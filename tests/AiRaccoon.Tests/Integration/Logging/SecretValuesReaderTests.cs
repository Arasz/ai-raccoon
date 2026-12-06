using AiRaccoon.Infrastructure.Observability;
using Dapper;
using Microsoft.Data.Sqlite;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Logging;

[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class SecretValuesReaderTests
{
    [RetryFact]
    public async Task Read_ReturnsOnlySecretValues_AndNothingWithoutASettingsTable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var reader = new SecretValuesReader();

        (await reader.ReadAsync(connection, ct)).ShouldBeEmpty();

        await connection.ExecuteAsync("CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        await connection.ExecuteAsync(
            "INSERT INTO settings VALUES ('embedding.apiKey', 'sk-secret'), ('retrieval.rrfK', '60')");

        (await reader.ReadAsync(connection, ct)).ShouldBe(["sk-secret"]);
    }
}
