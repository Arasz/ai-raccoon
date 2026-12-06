using Dapper;
using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Observability;

/// <summary>Reads the secret setting values to redact, over the caller's connection (writable or read-only).</summary>
public sealed class SecretValuesReader
{
    private const string TableExistsSql = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'settings'";

    private const string SelectSettingsSql = "SELECT key AS Key, value AS Value FROM settings";

    /// <summary>The values <c>RedactSecrets</c> takes; empty on a bank with no settings table.</summary>
    public async Task<IReadOnlyList<string>> ReadAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                TableExistsSql, cancellationToken: cancellationToken)) == 0)
        {
            return [];
        }

        var rows = await connection.QueryAsync<SettingRow>(new CommandDefinition(
            SelectSettingsSql, cancellationToken: cancellationToken));
        return rows.Select(static row => new SettingEntry(row.Key, row.Value)).GetSecrets();
    }

    private sealed record SettingRow(string Key, string Value);
}
