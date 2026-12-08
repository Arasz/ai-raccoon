using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Encryption;

/// <summary>
///     Enforces the "no hand-rolled crypto or security orchestration" invariant: key derivation goes
///     through a platform KDF, and raw hash primitives stay on the documented content-addressing sites.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class NoHandRolledCryptoTests
{
    /// <summary>The one file allowed to build a bank key; its legacy path exists only to rekey old banks (ADR-0012).</summary>
    private const string KeyDerivationSite = "AiRaccoon.Core/Encryption/SshKeyDerivation.cs";

    /// <summary>Raw primitives are fine for content addressing and integrity, never for deriving a key.</summary>
    private static readonly HashSet<string> ContentAddressingSites =
    [
        with(StringComparer.Ordinal),
        "AiRaccoon.Core/Memory/ContentHash.cs",
        "AiRaccoon.Infrastructure/Embedding/BundledModel.cs",
        // D1/D2: the one file-hash helper the manifest pin check and the download writer both use
        // (WP2 model download's LFS-oid verification, BundledResource IsVerified pattern; D1's
        // activation pin check) — content addressing, never key material.
        "AiRaccoon.Infrastructure/Embedding/FileHasher.cs",
        // D7 engine fingerprint: SHA-256 over the manifest file's bytes so a re-download with new
        // weights changes the fingerprint and re-embeds — content addressing, never key material.
        "AiRaccoon.Infrastructure/Embedding/EmbeddingService.cs",
        // ADR-0118 CoreML cache key: SHA-256 over the graph and weights content hashes, so a changed
        // graph or weights file lands in a fresh compiled-model directory. Content addressing only.
        "AiRaccoon.Infrastructure/Embedding/NeuralEngine/CoreMlCache.cs",
        // Decision replay receipts: SHA-256 over the serialized write payload so a reused request id
        // with different content is refused. Content addressing only.
        "AiRaccoon.Infrastructure/Decisions/DecisionService.cs",
        // Semantica import previews: SHA-256 over exact source and mapping bytes, not key material.
        "AiRaccoon.Infrastructure/Decisions/SemanticaImportPlan.cs",
        "AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs",
        "AiRaccoon.Infrastructure/Sqlite/SnippetFallback.cs",
        "AiRaccoon.Infrastructure/Sqlite/Memory/SqliteMemoryStore.cs",
        "AiRaccoon.Infrastructure/Watch/WatchDigestExecutor.cs",
        // S2 remote-blob authenticity: HMACSHA256.HashData tags a sync blob with a key already
        // derived via the platform KDF (HKDF.DeriveKey) — the raw call here applies that key, it
        // does not derive one, so this is the sanctioned "compose audited primitives" shape.
        // Narrowed to this one small component (not all of SyncService.cs) so the allowlist keeps
        // meaning "here is exactly where a raw primitive appears", not "here is a whole file that
        // happens to also do other things".
        "AiRaccoon.Infrastructure/Sync/SyncBlobAuthenticator.cs",
        // D1/D2 identity proof: SHA-256 is the domain-separated transcript digest and the keyId /
        // root fingerprint — a signature and content address, never key derivation (ECDSA with the
        // platform key is the only primitive used, and no key material is derived from the hash).
        "AiRaccoon/Hosting/Common/IdentityProof.cs"
    ];

    private static readonly Regex RawPrimitive =
        new(@"\b(MD5|SHA1|SHA256|SHA384|SHA512|HMAC(MD5|SHA\d+)?|TripleDES|DES|RC2)\s*\.", RegexOptions.Compiled);

    /// <summary>
    ///     Bans <c>PasswordDeriveBytes</c> outright and the obsolete <c>Rfc2898DeriveBytes</c>
    ///     instance constructor (its pre-.NET8 overloads default to SHA-1). The modern static
    ///     <c>Rfc2898DeriveBytes.Pbkdf2(...)</c> one-shot method — explicit hash algorithm, explicit
    ///     iteration count, no instance to misuse — is not obsolete and is not matched here;
    ///     <c>KeyCheckSidecar</c> (ADR-0111) is its one caller, pre-stretching a human-typed
    ///     passphrase before folding it into HKDF, which is a password KDF's actual job and not one
    ///     HKDF (fast by design, meant for already-high-entropy key material) can do.
    /// </summary>
    private static readonly Regex BannedKdf =
        new(@"\bPasswordDeriveBytes\b|\bnew\s+Rfc2898DeriveBytes\s*\(", RegexOptions.Compiled);

    [Fact]
    public void RawHashPrimitives_AppearOnlyOnDocumentedSites()
    {
        var offenders = ProductionSources()
            .Where(f => RawPrimitive.IsMatch(StripComments(File.ReadAllText(f.FullPath))))
            .Select(f => f.Relative)
            .Where(r => r != KeyDerivationSite && !ContentAddressingSites.Contains(r))
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty(
            "Raw hash primitives are for content addressing, not key material. If this is a content hash, "
            + "add the file to ContentAddressingSites; if it derives a key, use System.Security.Cryptography.HKDF.");
    }

    /// <summary>
    ///     Scoped to DeriveRawKey's own body, not the whole file, so a reverted DeriveRawKey can't hide
    ///     behind DeriveLegacyRawKey's still-correct HKDF.DeriveKey call elsewhere in the file.
    /// </summary>
    [Fact]
    public void BankKeyDerivation_RawKeyMethodSpecifically_UsesThePlatformKdf()
    {
        var derivation = ProductionSources().Single(f => f.Relative == KeyDerivationSite);
        var source = File.ReadAllText(derivation.FullPath);

        var body = ExtractMethodBody(source, "DeriveRawKey");

        body.ShouldContain("HKDF.DeriveKey",
            customMessage: "DeriveRawKey — the derivation new banks actually use — must call the platform KDF "
                           + "(ADR-0012), not a hand-assembled hash. An HKDF.DeriveKey call elsewhere in the file (e.g. only in "
                           + "DeriveLegacyRawKey) does not satisfy this.");
    }

    /// <summary>The method's own brace-balanced `{ … }` block, comments stripped — never the next method's leading doc comment.</summary>
    private static string ExtractMethodBody(string source, string methodName)
    {
        var signatureIndex = source.IndexOf($"string {methodName}(", StringComparison.Ordinal);
        signatureIndex.ShouldBeGreaterThanOrEqualTo(0, $"{methodName} not found — has it been renamed or moved?");

        var braceStart = source.IndexOf('{', signatureIndex);
        braceStart.ShouldBeGreaterThanOrEqualTo(0, $"{methodName}'s opening brace not found");

        var depth = 0;
        for (var i = braceStart; i < source.Length; i++)
        {
            switch (source[i])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return StripComments(source[braceStart..(i + 1)]);
                    }

                    break;
            }
        }

        throw new InvalidOperationException($"{methodName}'s closing brace not found — unbalanced braces?");
    }

    /// <summary>The obsolete instance shape stays banned even though the modern static one-shot method is now allowed.</summary>
    [Theory]
    [InlineData("new Rfc2898DeriveBytes(password, salt, 1000)")]
    [InlineData("new  Rfc2898DeriveBytes(password, salt, 1000, HashAlgorithmName.SHA1)")]
    [InlineData("var pdb = new PasswordDeriveBytes(password, salt);")]
    public void BannedKdf_StillMatchesTheObsoleteConstructorShape(string offendingLine) => BannedKdf.IsMatch(offendingLine).ShouldBeTrue();

    /// <summary>The modern, explicit, non-obsolete static method is the one exemption this gate grants (ADR-0111).</summary>
    [Fact]
    public void BannedKdf_DoesNotMatchTheModernStaticPbkdf2Method() => BannedKdf.IsMatch("Rfc2898DeriveBytes.Pbkdf2(keyBytes, salt, iterations, HashAlgorithmName.SHA256, TagLength)").ShouldBeFalse();

    [Fact]
    public void ObsoletePasswordKdfs_AreNotUsed()
    {
        var offenders = ProductionSources()
            .Where(f => BannedKdf.IsMatch(StripComments(File.ReadAllText(f.FullPath))))
            .Select(f => f.Relative)
            .ToList();

        offenders.ShouldBeEmpty("Use System.Security.Cryptography.HKDF for key derivation, or the modern static "
                                + "Rfc2898DeriveBytes.Pbkdf2 one-shot method to pre-stretch a human-typed passphrase before it (ADR-0111).");
    }

    private static IEnumerable<(string FullPath, string Relative)> ProductionSources()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(p => (p, Path.GetRelativePath(src, p).Replace(Path.DirectorySeparatorChar, '/')));
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AiRaccoon.slnx")))
        {
            dir = dir.Parent;
        }

        dir.ShouldNotBeNull("could not locate the repository root from the test output directory");
        return dir.FullName;
    }

    /// <summary>Line and block comments only — a mention in prose is not a use.</summary>
    private static string StripComments(string source) => Regex.Replace(Regex.Replace(source, @"/\*.*?\*/", "", RegexOptions.Singleline), @"//[^\n]*", "");
}
