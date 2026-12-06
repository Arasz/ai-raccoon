using System.Text;
using System.Text.RegularExpressions;

namespace AiRaccoon.Core.Memory.QueryGuard.Structural;

/// <summary>
///     30 shape statistics of a text — line layout, punctuation/character-class density, token
///     shape, prose markers — with no embedding and no domain vocabulary (docs/adr/0041). Ported
///     line-for-line from the research record's Python reference (`gen2/features.py`, 31 features)
///     with `compress_ratio` dropped: F5/F7 measured it contributes nothing once line-layout
///     features are present (0.963 held-out AUC with or without) and it was the only allocating
///     step, cutting p50 extraction cost from 0.141ms to 0.107ms. Pure, synchronous, no I/O.
/// </summary>
public static partial class StructuralNoiseFeatures
{
    public const int FeatureCount = 30;

    private static readonly HashSet<string> Pronouns =
    [
        with(StringComparer.Ordinal),
        "i", "we", "you", "my", "our", "your", "me", "us", "i'm", "we're",
        "you're", "i've", "we've", "mine", "yours", "ours"
    ];

    private static readonly HashSet<string> Stopwords =
    [
        with(StringComparer.Ordinal),
        "the", "a", "an", "is", "are", "was", "were", "be", "been", "to",
        "of", "and", "or", "but", "in", "on", "for", "with", "that",
        "this", "it", "as", "at", "by", "from", "not", "no", "so", "if",
        "then", "than", "because", "which", "what", "when", "how", "why",
        "do", "does", "did", "has", "have", "had", "can", "could",
        "should", "would", "will", "there", "their", "they", "its"
    ];

    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}|\d{2}:\d{2}:\d{2}[.,]?\d*|\d{4}/\d{2}/\d{2}")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8,}\b|\b[A-Za-z0-9+/]{24,}={0,2}\b")]
    private static partial Regex HexRunRegex();

    [GeneratedRegex(@"https?://|\bwww\.")]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"^[\s\-=_*#~+|.]{6,}$")]
    private static partial Regex SeparatorLineRegex();

    [GeneratedRegex(@"^\s+(at |File ""|from |in )")]
    private static partial Regex StackFrameLineRegex();

    [GeneratedRegex(@"^\s*[\w.\-\[\]]+\s*[:=]\s*\S")]
    private static partial Regex KeyValueLineRegex();

    [GeneratedRegex(@"[A-Za-z]+(?:'[A-Za-z]+)?|\S")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"[/\\][\w.\-]+[/\\]|^[/~.]?[\w.\-]*[/\\][\w.\-/\\]+$")]
    private static partial Regex PathTokenRegex();

    /// <summary>
    ///     Extracts the 30 shape statistics for <paramref name="text" />. Feature order:
    ///     log_chars, n_lines, mean_line_len, cv_line_len, max_line_len_norm,
    ///     frac_lines_indented, frac_lines_dup, frac_sep_lines, frac_kv_lines, frac_stack_frames,
    ///     punct_ratio, digit_ratio, upper_ratio, space_ratio, bracket_ratio, slash_ratio,
    ///     type_token_ratio, mean_token_len, frac_word_tokens, frac_dirty_tokens,
    ///     path_token_ratio, ansi_density, ts_density, hexrun_density, url_density,
    ///     pronoun_ratio, stopword_ratio, sentence_end_ratio, char_entropy, mean_words_per_line.
    /// </summary>
    internal static double[] ExtractTextFeatures(string text)
    {
        var features = new double[FeatureCount];
        if (text.Length == 0)
        {
            return features;
        }

        var lines = text.Split('\n');
        var lineCount = lines.Length;
        ExtractLineFeatures(lines, features);

        var characterProbability = ExtractCharacterFeatures(text, features, out var charCounts);
        var tokenCount = ExtractTokenFeatures(text, features);
        ExtractPathFeatures(text, features);
        ExtractPatternFeatures(text, lineCount, features);
        ExtractSentenceFeatures(text, tokenCount, lineCount, features);
        ExtractEntropyFeature(charCounts, characterProbability, features);

        return features;
    }

    private static void ExtractLineFeatures(string[] lines, double[] features)
    {
        var lineCount = lines.Length;
        var lineLens = new int[lineCount];
        double sumLen = 0, maxLen = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int indented = 0, dupCount = 0, sep = 0, kv = 0, sf = 0;
        for (var li = 0; li < lineCount; li++)
        {
            var line = lines[li];
            var len = CodepointCount(line);
            lineLens[li] = len;
            sumLen += len;
            if (len > maxLen)
            {
                maxLen = len;
            }

            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                indented++;
            }

            if (!seen.Add(line))
            {
                dupCount++;
            }

            if (SeparatorLineRegex().IsMatch(line))
            {
                sep++;
            }

            if (KeyValueLineRegex().IsMatch(line))
            {
                kv++;
            }

            if (StackFrameLineRegex().IsMatch(line))
            {
                sf++;
            }
        }

        var meanLen = sumLen / lineCount;
        double varSum = 0;
        foreach (var len in lineLens)
        {
            var d = len - meanLen;
            varSum += d * d;
        }

        var cv = meanLen > 0 ? Math.Sqrt(varSum / lineCount) / meanLen : 0;
        features[1] = Math.Log(1 + lineCount);
        features[2] = meanLen;
        features[3] = cv;
        features[4] = Math.Log(1 + maxLen);
        features[5] = (double)indented / lineCount;
        features[6] = (double)dupCount / lineCount;
        features[7] = (double)sep / lineCount;
        features[8] = (double)kv / lineCount;
        features[9] = (double)sf / lineCount;
    }

    private static int ExtractCharacterFeatures(string text, double[] features, out Dictionary<int, int> charCounts)
    {
        int runeCount = 0, punctuationCount = 0, digits = 0, upper = 0, space = 0, brack = 0, slash = 0;
        charCounts = [];
        foreach (var rune in text.EnumerateRunes())
        {
            runeCount++;
            if (Rune.IsWhiteSpace(rune))
            {
                space++;
            }
            else if (Rune.IsDigit(rune))
            {
                digits++;
            }
            else if (!Rune.IsLetterOrDigit(rune))
            {
                punctuationCount++;
                switch (rune.Value)
                {
                    case '{' or '}' or '[' or ']' or '(' or ')' or '<' or '>':
                        brack++;
                        break;
                    case '/' or '\\':
                        slash++;
                        break;
                }
            }

            if (Rune.IsUpper(rune))
            {
                upper++;
            }

            charCounts[rune.Value] = charCounts.TryGetValue(rune.Value, out var c) ? c + 1 : 1;
        }

        features[0] = Math.Log(1 + runeCount);
        features[10] = (double)punctuationCount / runeCount;
        features[11] = (double)digits / runeCount;
        features[12] = (double)upper / runeCount;
        features[13] = (double)space / runeCount;
        features[14] = (double)brack / runeCount;
        features[15] = (double)slash / runeCount;
        return runeCount;
    }

    private static int ExtractTokenFeatures(string text, double[] f)
    {
        // .NET regex matches \S per UTF-16 code unit, so a lone astral-plane character (e.g. an
        // emoji seen in real proc_notif output) yields two adjacent 1-char matches — Python's re
        // (codepoint-based) yields one. MergeSurrogatePairMatches folds those back into a single
        // logical token to keep nt/uniqueTokens/etc. in parity with the reference implementation.
        var tokens = MergeSurrogatePairMatches(text, TokenRegex().Matches(text));
        var nt = Math.Max(tokens.Count, 1);
        var uniqueTokens = new HashSet<string>(StringComparer.Ordinal);
        double tokenLenSum = 0;
        int wordTokens = 0, dirtyTokens = 0, pronounTokens = 0, stopwordTokens = 0;
        foreach (var token in tokens)
        {
            tokenLenSum += CodepointCount(token);
            var lower = token.ToLowerInvariant();
            uniqueTokens.Add(lower);

            var allAlpha = true;
            foreach (var ch in token)
            {
                if (char.IsLetter(ch))
                {
                    continue;
                }

                allAlpha = false;
                break;
            }

            var asciiLowerWord = true;
            foreach (var ch in lower)
            {
                if (ch is >= 'a' and <= 'z')
                {
                    continue;
                }

                asciiLowerWord = false;
                break;
            }

            if (asciiLowerWord)
            {
                wordTokens++;
            }

            if (!allAlpha)
            {
                dirtyTokens++;
            }

            if (Pronouns.Contains(lower))
            {
                pronounTokens++;
            }

            if (Stopwords.Contains(lower))
            {
                stopwordTokens++;
            }
        }

        f[16] = (double)uniqueTokens.Count / nt;
        f[17] = tokenLenSum / nt;
        f[18] = (double)wordTokens / nt;
        f[19] = (double)dirtyTokens / nt;
        f[25] = (double)pronounTokens / nt;
        f[26] = (double)stopwordTokens / nt;
        return nt;
    }

    private static void ExtractPathFeatures(string text, double[] f)
    {
        var whitespaceTokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var pathTokens = 0;
        foreach (var token in whitespaceTokens)
        {
            if (PathTokenRegex().IsMatch(token))
            {
                pathTokens++;
            }
        }

        f[20] = (double)pathTokens / Math.Max(whitespaceTokens.Length, 1);
    }

    private static void ExtractPatternFeatures(string text, int nl, double[] f)
    {
        f[21] = (double)AnsiRegex().Count(text) / nl;
        f[22] = (double)TimestampRegex().Count(text) / nl;
        f[23] = (double)HexRunRegex().Count(text) / nl;
        f[24] = (double)UrlRegex().Count(text) / nl;
    }

    private static void ExtractSentenceFeatures(string text, int nt, int nl, double[] f)
    {
        double sentenceEnds = 0;
        for (var i = 0; i + 1 < text.Length; i++)
        {
            if (text[i] is '.' or '?' or '!' && text[i + 1] is ' ' or '\n')
            {
                sentenceEnds++;
            }
        }

        f[27] = sentenceEnds / nt;
        f[29] = (double)nt / nl;
    }

    private static void ExtractEntropyFeature(Dictionary<int, int> charCounts, int codepointN, double[] f)
    {
        double entropy = 0;
        foreach (var count in charCounts.Values)
        {
            var p = (double)count / codepointN;
            entropy -= p * Math.Log2(p);
        }

        f[28] = entropy;
    }

    /// <summary>
    ///     Folds adjacent 1-char matches that together form a surrogate pair into one logical
    ///     token, so token statistics match Python re's codepoint-based matching. See the
    ///     provenance note at the call site.
    /// </summary>
    private static List<string> MergeSurrogatePairMatches(string text, MatchCollection matches)
    {
        var tokens = new List<string>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (m.Length == 1 && char.IsHighSurrogate(m.Value[0]) && i + 1 < matches.Count)
            {
                var next = matches[i + 1];
                if (next.Length == 1 && char.IsLowSurrogate(next.Value[0]) && next.Index == m.Index + m.Length)
                {
                    tokens.Add(text.Substring(m.Index, 2));
                    i++;
                    continue;
                }
            }

            tokens.Add(m.Value);
        }

        return tokens;
    }

    /// <summary>Unicode codepoint count of <paramref name="span" /> — matches Python's len(), unlike .NET's UTF-16 String.Length.</summary>
    private static int CodepointCount(ReadOnlySpan<char> span)
    {
        var count = 0;
        var i = 0;
        while (i < span.Length)
        {
            i += char.IsHighSurrogate(span[i]) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]) ? 2 : 1;
            count++;
        }

        return count;
    }
}
