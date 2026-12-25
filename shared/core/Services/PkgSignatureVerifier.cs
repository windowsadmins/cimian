using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cimian.Core.Services;

/// <summary>
/// Verifies the signature of a .pkg package, as cimipkg writes it: a signature block at the
/// end of build-info.yaml, made with the signer's private key over the hash of every other
/// file and over every byte of build-info.yaml ahead of the block. Anything that cannot be
/// read or is not understood fails.
/// </summary>
public static class PkgSignatureVerifier
{
    private const string BuildInfoName = "build-info.yaml";
    private const string CodeSigningOid = "1.3.6.1.5.5.7.3.3";
    private const int MaxBuildInfoBytes = 1024 * 1024;

    /// <param name="packagePath">The .pkg file.</param>
    /// <param name="allowedSigners">
    /// Signers to accept: SHA-1 or SHA-256 certificate thumbprints, or full certificate
    /// subjects. Null skips this check, which only reporting may do; an empty list accepts nobody.
    /// </param>
    /// <param name="trustedRoots">
    /// Roots to chain to in place of this computer's, for tests. Null uses the computer's.
    /// </param>
    public static (bool Valid, string Details) Verify(
        string packagePath,
        IReadOnlyCollection<string>? allowedSigners,
        X509Certificate2Collection? trustedRoots = null)
    {
        try
        {
            var (contentHash, buildInfo) = ReadPackage(packagePath);
            if (buildInfo == null)
            {
                return (false, "Package is not signed");
            }

            var (body, signature) = SplitSignature(buildInfo);
            if (signature == null || string.IsNullOrEmpty(signature.Signature)
                || string.IsNullOrEmpty(signature.SignerCertificate))
            {
                return (false, "Package has no cryptographic signature (unsigned, or signed by an older cimipkg)");
            }

            using var certificate = X509CertificateLoader.LoadCertificate(
                Convert.FromBase64String(signature.SignerCertificate));

            var algorithm = signature.SignatureAlgorithm ?? string.Empty;
            var message = Encoding.UTF8.GetBytes(
                "cimian-pkg-signature-v2\n" +
                $"algorithm:{algorithm}\n" +
                $"content_hash:{contentHash}\n" +
                $"build_info_sha256:{Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant()}\n");

            if (!VerifyBytes(certificate, algorithm, message, Convert.FromBase64String(signature.Signature)))
            {
                return (false, "Signature does not match the package: it was changed after signing");
            }

            if (CheckCertificate(certificate, trustedRoots) is { } problem)
            {
                return (false, problem);
            }

            if (allowedSigners != null && !IsAllowed(certificate, allowedSigners))
            {
                return (false, $"Signer is not in PkgAllowedSigners: {certificate.Subject} ({certificate.Thumbprint})");
            }

            return (true, $"signed by {certificate.Subject} ({certificate.Thumbprint})");
        }
        catch (Exception ex)
        {
            return (false, $"Signature could not be verified: {ex.Message}");
        }
    }

    /// <summary>
    /// Hashes every file but the root build-info.yaml and returns that file's bytes. Entry
    /// names that could land on the same file, or outside the package, are refused, since
    /// the installer extracts by name.
    /// </summary>
    private static (string ContentHash, byte[]? BuildInfo) ReadPackage(string packagePath)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        byte[]? buildInfo = null;

        foreach (var entry in archive.Entries)
        {
            var isDirectory = entry.FullName.EndsWith('/');
            var path = isDirectory ? entry.FullName[..^1] : entry.FullName;

            if (path.IndexOfAny(['\\', ':', '|']) >= 0
                || path.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' '))
                || !names.Add(path)
                || (isDirectory && entry.Length != 0))
            {
                throw new InvalidDataException($"unsafe or repeated entry name '{entry.FullName}'");
            }

            if (isDirectory)
            {
                continue;
            }

            using var stream = entry.Open();
            if (path.Equals(BuildInfoName, StringComparison.OrdinalIgnoreCase))
            {
                if (path != BuildInfoName || entry.Length > MaxBuildInfoBytes)
                {
                    throw new InvalidDataException($"unacceptable '{entry.FullName}'");
                }

                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                buildInfo = copy.ToArray();
                continue;
            }

            hashes[path] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        // Must match cimipkg: "path:hash|" per file, in case-insensitive ordinal order.
        var combined = new StringBuilder();
        foreach (var (name, hash) in hashes)
        {
            combined.Append(name).Append(':').Append(hash).Append('|');
        }

        return (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(combined.ToString()))).ToLowerInvariant(),
            buildInfo);
    }

    /// <summary>
    /// Splits build-info.yaml at its last top-level "signature:" line. Everything after that
    /// line has to belong to the block, because only what comes before it is signed.
    /// </summary>
    private static (byte[] Body, SignatureBlock? Signature) SplitSignature(byte[] buildInfo)
    {
        var header = "\nsignature:"u8;
        var start = buildInfo.AsSpan().LastIndexOf(header);
        if (start < 0)
        {
            return (buildInfo, null);
        }
        start++;

        var block = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buildInfo, start, buildInfo.Length - start);
        var lines = block.Replace("\r\n", "\n").Split('\n');
        if (lines[0] != "signature:"
            || lines.Skip(1).Any(line => line.Length > 0 && line[0] != ' ')
            || block.Replace("\r\n", "\n").IndexOfAny(['\r', '\u0085', '\u2028', '\u2029']) >= 0)
        {
            throw new InvalidDataException("the signature block is not at the end of build-info.yaml");
        }

        var parsed = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<SignedBuildInfo>(block);

        return (buildInfo[..start], parsed?.Signature);
    }

    private sealed class SignedBuildInfo
    {
        public SignatureBlock? Signature { get; set; }
    }

    private sealed class SignatureBlock
    {
        [YamlMember(Alias = "signature_algorithm")]
        public string? SignatureAlgorithm { get; set; }

        [YamlMember(Alias = "signature")]
        public string? Signature { get; set; }

        [YamlMember(Alias = "signer_certificate")]
        public string? SignerCertificate { get; set; }
    }

    private static bool VerifyBytes(X509Certificate2 certificate, string algorithm, byte[] message, byte[] signature)
    {
        switch (algorithm)
        {
            case "RSA-SHA256":
                using (var rsa = certificate.GetRSAPublicKey())
                {
                    return rsa?.VerifyData(message, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) == true;
                }
            case "ECDSA-SHA256":
                using (var ecdsa = certificate.GetECDsaPublicKey())
                {
                    return ecdsa?.VerifyData(message, signature, HashAlgorithmName.SHA256) == true;
                }
            default:
                return false;
        }
    }

    /// <summary>
    /// Why the signer's certificate cannot be trusted, or null. It must be a code signing
    /// certificate, in date, not revoked, and chain to a root this computer trusts.
    /// Revocation that cannot be checked (offline, or no revocation list) is accepted.
    /// </summary>
    private static string? CheckCertificate(X509Certificate2 certificate, X509Certificate2Collection? trustedRoots)
    {
        var forCodeSigning = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == CodeSigningOid));
        if (!forCodeSigning)
        {
            return "Signer certificate is not a code signing certificate";
        }

        using var chain = new X509Chain(useMachineContext: true);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningOid));
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.VerificationFlags =
            X509VerificationFlags.IgnoreEndRevocationUnknown |
            X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown;
        chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(15);
        if (trustedRoots != null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(trustedRoots);
        }

        if (chain.Build(certificate))
        {
            return null;
        }

        var reasons = string.Join(", ", chain.ChainStatus.Select(s => s.Status).Distinct());
        return $"Signer certificate is not trusted: {reasons}";
    }

    private static bool IsAllowed(X509Certificate2 certificate, IReadOnlyCollection<string> allowedSigners)
    {
        var sha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (var entry in allowedSigners)
        {
            var value = entry?.Trim() ?? string.Empty;
            // A subject has to match whole; part of one would let a look-alike name through.
            if (value.Contains('='))
            {
                if (value.Equals(certificate.Subject, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                continue;
            }

            var thumbprint = value.Replace(" ", string.Empty).Replace(":", string.Empty);
            if (thumbprint.Equals(certificate.Thumbprint, StringComparison.OrdinalIgnoreCase)
                || thumbprint.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
