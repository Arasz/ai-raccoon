using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Observability;

/// <summary>Reads the secret setting values to redact, over the caller's connection (writable or read-only).</summary>
public interface ISecretValuesReader
{
    /// <summary>The values <c>RedactSecrets</c> takes; empty on a bank with no settings table.</summary>
    Task<IReadOnlyList<string>> ReadAsync(SqliteConnection connection, CancellationToken cancellationToken);
}
