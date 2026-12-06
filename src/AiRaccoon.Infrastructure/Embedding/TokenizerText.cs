namespace AiRaccoon.Infrastructure.Embedding;

/// <summary>Makes text safe for a tokenizer that normalizes it.</summary>
internal static class TokenizerText
{
    /// <summary>
    ///     Replaces each unpaired surrogate and U+FFFE with U+FFFD: <c>string.Normalize</c> throws on
    ///     both (ADR-0154, ADR-0160).
    /// </summary>
    public static string ReplaceInvalidCharacters(string text)
    {
        var span = text.AsSpan();
        if (span.IndexOfAnyInRange('\uD800', '\uDFFF') < 0 && !span.Contains('\uFFFE'))
        {
            return text;
        }

        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(chars[i]) || chars[i] == '\uFFFE')
            {
                chars[i] = '\uFFFD';
            }
        }

        return new string(chars);
    }
}
