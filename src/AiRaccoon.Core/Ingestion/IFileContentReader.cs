namespace AiRaccoon.Core.Ingestion;

/// <summary>The watched file's whole text, read once per digest; a seam so a test can prove no read happened.</summary>
public interface IFileContentReader
{
    /// <summary>The file's content in full; the exception the read raised, never an empty string, when it fails.</summary>
    Task<string> ReadAsync(string path, CancellationToken cancellationToken = default);
}
