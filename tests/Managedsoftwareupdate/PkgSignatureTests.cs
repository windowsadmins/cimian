using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Services;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// What PkgRequireSignature accepts. The fixtures were built and signed by cimipkg itself,
/// with throwaway certificates whose keys were discarded; the other packages are signed here
/// with keys held only in memory.
/// </summary>
public sealed class PkgSignatureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"cimian_sig_{Guid.NewGuid():N}");

    public PkgSignatureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Fixture(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "fixtures", "pkg-signature", name);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(name);
    }

    private static X509Certificate2 Certificate(int notBeforeDays = -1, int notAfterDays = 1,
        bool codeSigning = true, string name = "CN=Signature Test")
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(codeSigning ? "1.3.6.1.5.5.7.3.3" : "1.3.6.1.5.5.7.3.1") }, critical: false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(notBeforeDays), DateTimeOffset.UtcNow.AddDays(notAfterDays));
    }

    private const string Body =
        "product:\n  name: Example\n  version: 1.0\n  identifier: com.example.app\ninstall_location: C:\\Example\n";

    private static Dictionary<string, string> Files() => new()
    {
        ["payload/app.txt"] = "app",
        ["scripts/postinstall.ps1"] = "Write-Output done",
    };

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Sign(X509Certificate2 certificate, Dictionary<string, string> files, string body = Body)
    {
        var listing = string.Concat(files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{f.Key}:{Hex(Encoding.UTF8.GetBytes(f.Value))}|"));
        var message = Encoding.UTF8.GetBytes(
            "cimian-pkg-signature-v2\nalgorithm:RSA-SHA256\n" +
            $"content_hash:{Hex(Encoding.UTF8.GetBytes(listing))}\n" +
            $"build_info_sha256:{Hex(Encoding.UTF8.GetBytes(body))}\n");
        using var key = certificate.GetRSAPrivateKey()!;
        var signature = key.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return body +
            "signature:\n  signature_algorithm: RSA-SHA256\n" +
            $"  signature: {Convert.ToBase64String(signature)}\n" +
            $"  signer_certificate: {Convert.ToBase64String(certificate.RawData)}\n";
    }

    private string Package(string? buildInfo, Dictionary<string, string> files, params (string Name, string Text)[] extra)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pkg");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entries = files.Select(f => (f.Key, f.Value)).ToList();
        if (buildInfo != null) entries.Add(("build-info.yaml", buildInfo));
        entries.AddRange(extra);
        foreach (var (name, text) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }
        return path;
    }

    private static (bool Valid, string Details) Verify(string package, X509Certificate2 signer,
        X509Certificate2? trusted = null, params string[] allowed) =>
        PkgSignatureVerifier.Verify(package, allowed.Length > 0 ? allowed : [signer.Thumbprint],
            new X509Certificate2Collection(trusted ?? signer));

    private void Refused(string package, X509Certificate2 signer, string reason)
    {
        var (valid, details) = Verify(package, signer);
        Assert.False(valid);
        Assert.Contains(reason, details);
    }

    [Theory]
    [InlineData("rsa")]
    [InlineData("ecdsa")]
    public void PackageSignedByCimipkg_IsAccepted(string name)
    {
        using var signer = X509CertificateLoader.LoadCertificateFromFile(Fixture($"{name}.cer"));

        var (valid, details) = Verify(Fixture($"{name}.pkg"), signer);

        Assert.True(valid, details);
    }

    [Fact]
    public void SignerCanBeNamedByThumbprintOrWholeSubject()
    {
        using var signer = Certificate();
        var package = Package(Sign(signer, Files()), Files());

        Assert.True(Verify(package, signer, allowed: signer.Thumbprint.ToLowerInvariant()).Valid);
        Assert.True(Verify(package, signer, allowed: signer.GetCertHashString(HashAlgorithmName.SHA256)).Valid);
        Assert.True(Verify(package, signer, allowed: "CN=Signature Test").Valid);
        Assert.False(Verify(package, signer, allowed: "CN=Signature").Valid);
        Assert.False(Verify(package, signer, allowed: "Signature Test").Valid);
    }

    [Fact]
    public void ChangedPayload_IsRefused()
    {
        using var signer = Certificate();
        var changed = Files();
        changed["payload/app.txt"] = "other";

        Refused(Package(Sign(signer, Files()), changed), signer, "changed after signing");
    }

    [Theory]
    [InlineData("com.example.app", "com.example.other")]
    [InlineData("version: 1.0", "version: 2.0")]
    [InlineData("C:\\Example", "C:\\Windows")]
    public void ChangedBuildInfoField_IsRefused(string from, string to)
    {
        using var signer = Certificate();

        Refused(Package(Sign(signer, Files()).Replace(from, to), Files()), signer, "changed after signing");
    }

    [Theory]
    [InlineData("install_location: C:\\Windows\n")]
    [InlineData("  x: 1\rinstall_location: C:\\Windows\n")]
    public void FieldAppendedAfterTheSignature_IsRefused(string appended)
    {
        using var signer = Certificate();

        Refused(Package(Sign(signer, Files()) + appended, Files()), signer, "not at the end");
    }

    [Fact]
    public void AnotherSigner_IsRefused()
    {
        using var signer = Certificate();
        using var other = Certificate(name: "CN=Someone Else");
        var package = Package(Sign(other, Files()), Files());

        var (valid, details) = Verify(package, signer, trusted: other);

        Assert.False(valid);
        Assert.Contains("not in PkgAllowedSigners", details);
    }

    [Fact]
    public void ExpiredCertificate_IsRefused()
    {
        using var signer = Certificate(notBeforeDays: -10, notAfterDays: -1);

        Refused(Package(Sign(signer, Files()), Files()), signer, "NotTimeValid");
    }

    [Fact]
    public void CertificateTheComputerDoesNotTrust_IsRefused()
    {
        using var signer = Certificate();

        var (valid, details) = PkgSignatureVerifier.Verify(Package(Sign(signer, Files()), Files()), [signer.Thumbprint]);

        Assert.False(valid);
        Assert.Contains("not trusted", details);
    }

    [Fact]
    public void CertificateNotForCodeSigning_IsRefused()
    {
        using var signer = Certificate(codeSigning: false);

        Refused(Package(Sign(signer, Files()), Files()), signer, "not a code signing certificate");
    }

    [Fact]
    public void OldStyleSignedHash_IsRefused()
    {
        using var signer = Certificate();
        var old = Body + "signature:\n  algorithm: SHA256\n  package_hash: abc\n  signed_hash: c2lnbmVk\n" +
            $"  certificate:\n    thumbprint: {signer.Thumbprint}\n    not_after: 2999-01-01\n";

        Refused(Package(old, Files()), signer, "older cimipkg");
    }

    [Fact]
    public void MissingSignature_IsRefused()
    {
        using var signer = Certificate();

        Refused(Package(Body, Files()), signer, "no cryptographic signature");
        Refused(Package(null, Files()), signer, "not signed");
        Refused(Path.Combine(_dir, "absent.pkg"), signer, "could not be verified");
    }

    [Theory]
    [InlineData("payload/build-info.yaml")]
    [InlineData("scripts/BUILD-INFO.yaml")]
    public void NestedBuildInfoAddedAfterSigning_IsRefused(string name)
    {
        using var signer = Certificate();

        Refused(Package(Sign(signer, Files()), Files(), (name, "smuggled")), signer, "changed after signing");
    }

    [Theory]
    [InlineData("build-info.yaml")]
    [InlineData("Build-Info.yaml")]
    [InlineData("./build-info.yaml")]
    [InlineData("build-info.yaml.")]
    [InlineData("payload\\app.txt")]
    [InlineData("payload/APP.txt")]
    public void EntryThatCouldOverwriteASignedFile_IsRefused(string name)
    {
        using var signer = Certificate();

        Refused(Package(Sign(signer, Files()), Files(), (name, "smuggled")), signer, "unsafe or repeated");
    }

    private static InstallerService Installer(bool required, params string[] signers) =>
        new(new CimianConfig { PkgRequireSignature = required, PkgAllowedSigners = signers.ToList() });

    [Fact]
    public void Required_AcceptsAnAllowedSigner()
    {
        using var signer = Certificate();
        var package = Package(Sign(signer, Files()), Files());

        Assert.True(Installer(true, signer.Thumbprint)
            .CheckPkgSignature("x", package, new X509Certificate2Collection(signer)).Allowed);
    }

    [Fact]
    public void Required_WithNoAllowedSigner_RefusesEverything()
    {
        using var signer = Certificate();
        var package = Package(Sign(signer, Files()), Files());

        var (allowed, error) = Installer(true).CheckPkgSignature("x", package, new X509Certificate2Collection(signer));

        Assert.False(allowed);
        Assert.Contains("PkgAllowedSigners", error);
    }

    [Fact]
    public void NotRequired_AllowsAnUnsignedPackage() =>
        Assert.True(Installer(false).CheckPkgSignature("x", Package(Body, Files())).Allowed);

    private (string Flag, SelfUpdateService.SelfUpdateMetadata Metadata) Scheduled(string package)
    {
        var flag = Path.Combine(_dir, $"{Guid.NewGuid():N}.flag");
        File.WriteAllText(flag, $"Item: Cimian\nInstallerType: pkg\nLocalFile: {package}\n");
        return (flag, new SelfUpdateService.SelfUpdateMetadata { Item = "Cimian", InstallerType = "pkg", LocalFile = package });
    }

    private string? Prepare((string Flag, SelfUpdateService.SelfUpdateMetadata Metadata) scheduled,
        X509Certificate2 signer, string? untrusted = null) =>
        SelfUpdateService.PrepareInstaller(scheduled.Flag, scheduled.Metadata,
            new PkgSignatureSettings { PkgRequireSignature = true, PkgAllowedSigners = [signer.Thumbprint] },
            Path.Combine(_dir, "staging"), _ => untrusted, _ => { }, new X509Certificate2Collection(signer));

    [Fact]
    public void SelfUpdate_RunsACopyThatALaterDownloadCannotChange()
    {
        using var signer = Certificate();
        var package = Package(Sign(signer, Files()), Files());
        var original = File.ReadAllBytes(package);

        var staged = Prepare(Scheduled(package), signer);
        File.WriteAllText(package, "overwritten");

        Assert.NotNull(staged);
        Assert.NotEqual(package, staged);
        Assert.Equal(original, File.ReadAllBytes(staged));
    }

    [Fact]
    public void SelfUpdate_FileSwappedAfterTheCheck_IsRefusedAndDiscarded()
    {
        using var signer = Certificate();
        var package = Package(Sign(signer, Files()), Files());
        Assert.True(Installer(true, signer.Thumbprint)
            .CheckPkgSignature("Cimian", package, new X509Certificate2Collection(signer)).Allowed);
        var scheduled = Scheduled(package);

        File.Copy(Package(Body, Files()), package, overwrite: true);

        Assert.Null(Prepare(scheduled, signer));
        Assert.False(File.Exists(package));
        Assert.False(File.Exists(scheduled.Flag));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "staging")));
    }

    [Fact]
    public void SelfUpdate_StagingFolderOthersCanWrite_IsRefused()
    {
        using var signer = Certificate();
        var scheduled = Scheduled(Package(Sign(signer, Files()), Files()));

        Assert.Null(Prepare(scheduled, signer, untrusted: "Users can write it"));
    }

    [Fact]
    public void RejectedPackage_ClearsOnlyAFlagThatNamesIt()
    {
        var rejected = Package(Body, Files());
        var stale = Scheduled(rejected);
        var other = Scheduled(Package(Body, Files()));

        SelfUpdateService.DiscardRejected(other.Flag, rejected);
        Assert.True(File.Exists(other.Flag));
        Assert.False(File.Exists(rejected));

        SelfUpdateService.DiscardRejected(stale.Flag, rejected);
        Assert.False(File.Exists(stale.Flag));
    }

    [Fact]
    public void SelfUpdateSettings_AreReadFromConfigYaml()
    {
        var settings = PkgSignatureSettings.Parse(
            "SoftwareRepoURL: https://example.com\nPkgRequireSignature: true\nPkgAllowedSigners:\n  - ABC\n");

        Assert.True(settings.PkgRequireSignature);
        Assert.Equal(["ABC"], settings.PkgAllowedSigners);
    }

    [Fact]
    public void BlankAllowedSignersKey_MeansNoSigner()
    {
        var parsed = PkgSignatureSettings.Parse("PkgRequireSignature: true\nPkgAllowedSigners:\n");
        Assert.Empty(parsed.PkgAllowedSigners);
        Assert.Empty(new CimianConfig { PkgAllowedSigners = null! }.PkgAllowedSigners);

        using var signer = Certificate();
        var scheduled = Scheduled(Package(Sign(signer, Files()), Files()));
        Assert.Null(SelfUpdateService.PrepareInstaller(scheduled.Flag, scheduled.Metadata, parsed,
            Path.Combine(_dir, "staging"), _ => null, _ => { }, new X509Certificate2Collection(signer)));
    }

    private PkgSignatureSettings Settings(string? yaml, Dictionary<string, object>? policy = null)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yaml");
        if (yaml != null) File.WriteAllText(path, yaml);
        return PkgSignatureSettings.Load(path, _ => null, null, policy);
    }

    [Fact]
    public void MissingConfig_RequiresASignatureFromNobody()
    {
        var settings = Settings(yaml: null);

        Assert.True(settings.PkgRequireSignature);
        Assert.Empty(settings.PkgAllowedSigners);
    }

    [Fact]
    public void MissingConfig_TakesWhatPolicySupplies()
    {
        Assert.False(Settings(null, new() { ["PkgRequireSignature"] = 0 }).PkgRequireSignature);

        var named = Settings(null, new() { ["PkgAllowedSigners"] = new[] { "ABC" } });
        Assert.True(named.PkgRequireSignature);
        Assert.Equal(["ABC"], named.PkgAllowedSigners);
    }

    [Fact]
    public void PresentConfigWithoutTheKey_DoesNotRequireASignature() =>
        Assert.False(Settings("SoftwareRepoURL: https://example.com\n").PkgRequireSignature);

    [Theory]
    [InlineData("pkg")]
    [InlineData("nupkg")]
    public void DetachedSelfUpdate_RunsThePreparedFile(string type)
    {
        var sbin = Path.Combine(_dir, "installer.exe");
        File.WriteAllText(sbin, "");
        var prepared = Path.Combine(_dir, "staging", "prepared.pkg");

        var command = SelfUpdateService.DetachedCommand(type, prepared, _ => { }, sbin);

        Assert.Equal($"--pkg \"{prepared}\" --target / --verbose", command!.Value.Arguments);
    }

    [Fact]
    public void SelfUpdate_NupkgTypedPkgFile_IsStagedAndChecked()
    {
        using var signer = Certificate();
        var package = Package(Sign(signer, Files()), Files());
        var scheduled = Scheduled(package);
        scheduled.Metadata.InstallerType = "nupkg";

        Assert.NotEqual(package, Prepare(scheduled, signer));
    }
}
