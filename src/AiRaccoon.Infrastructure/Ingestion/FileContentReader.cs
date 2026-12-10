using AiRaccoon.Core.Ingestion;

namespace AiRaccoon.Infrastructure.Ingestion;

/// <summary>The default reader: the whole file, exactly as the digest hashed it before.</summary>
public sealed class FileContentReader : IFileContentReader
{
    public Task<string> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        File.ReadAllTextAsync(path, cancellationToken);
}
