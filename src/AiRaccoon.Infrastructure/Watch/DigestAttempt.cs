namespace AiRaccoon.Infrastructure.Watch;

/// <summary>The second a digest started and the file's length then; a later change must stay due for the next scan.</summary>
public readonly record struct DigestAttempt(long StartedAt, long? Size)
{
    public static DigestAttempt Begin(string path, TimeProvider timeProvider)
    {
        var file = new FileInfo(path);
        return new DigestAttempt(timeProvider.GetUtcNow().ToUnixTimeSeconds(), file.Exists ? file.Length : null);
    }
}
