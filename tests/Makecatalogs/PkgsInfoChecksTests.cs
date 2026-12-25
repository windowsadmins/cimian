using Xunit;
using Cimian.CLI.Makecatalogs.Services;

namespace Cimian.Tests.Makecatalogs;

/// <summary>What makecatalogs warns a client would ignore or misread.</summary>
public class PkgsInfoChecksTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), $"pkgsinfochecks_{Guid.NewGuid():N}");

    public PkgsInfoChecksTests() => Directory.CreateDirectory(Path.Combine(_repo, "pkgsinfo"));

    public void Dispose() => Directory.Delete(_repo, true);

    private List<string> Check(params string[] pkgsinfo)
    {
        for (var i = 0; i < pkgsinfo.Length; i++)
            File.WriteAllText(Path.Combine(_repo, "pkgsinfo", $"item{i}.yaml"), pkgsinfo[i]);

        return PkgsInfoChecks.Check(new CatalogBuilder(_ => { }, _ => { }, _ => { }).ScanRepo(_repo));
    }

    [Fact]
    public void ACorrectItemRaisesNothing()
    {
        var warnings = Check(
            "name: Base-Tool\nversion: '1.0'\n",
            "name: App\nversion: '2.0'\nnotes: ours\n_metadata:\n  by: me\nOnDemand: false\nrestart_action: RequireRestart\n" +
            "supported_architectures: [x64, arm64]\nrequires: [Base-Tool, Base-Tool-1.0, base-tool--1.0]\n" +
            "installer:\n  type: msi\n  location: a.msi\n  args: [/qn]\n" +
            "uninstaller:\n- type: exe\n  command: C:\\x.exe\n" +
            "installs:\n- type: file\n  path: C:\\x.exe\n  key_path: C:\\x.exe\n");

        Assert.Empty(warnings);
    }

    [Fact]
    public void MisspelledKeysAreNamedWithASuggestion()
    {
        var warnings = Check("name: App\nversion: '1.0'\non_demand: true\nblocking_application: [x]\n" +
                             "installer:\n  lcation: a.msi\n  arguments: [/qn]\nreceipts: []\n");

        Assert.Contains(warnings, w => w.Contains("'on_demand'") && w.Contains("'OnDemand'"));
        Assert.Contains(warnings, w => w.Contains("'blocking_application'") && w.Contains("'blocking_applications'"));
        Assert.Contains(warnings, w => w.Contains("'installer.lcation'") && w.Contains("'location'"));
        Assert.Contains(warnings, w => w.EndsWith("unknown key 'receipts'"));
        Assert.Equal(4, warnings.Count);
    }

    [Fact]
    public void ArgumentsBesideArgsIsReportedAsUnused()
    {
        var warnings = Check("name: App\nversion: '1.0'\ninstaller:\n  args: [/qn]\n  arguments: [/passive]\n");

        Assert.Contains("clients use args", Assert.Single(warnings));
    }

    [Fact]
    public void UnrecognisedValuesAndMissingReferencesAreReported()
    {
        var warnings = Check("name: App\nversion: '1.0'\nrestart_action: requirerestart\nsupported_architectures: [ia64]\n" +
                             "installer:\n  type: msu\ninstalls:\n- type: plist\n  path: x\n- version: '1'\nrequires: [Gone]\nupdate_for: [Gone-2.0]\n");

        Assert.Contains(warnings, w => w.Contains("restart_action 'requirerestart'") && w.Contains("'RequireRestart'"));
        Assert.Contains(warnings, w => w.Contains("'ia64'"));
        Assert.Contains(warnings, w => w.Contains("installer.type 'msu'"));
        Assert.Contains(warnings, w => w.Contains("installs type 'plist'"));
        Assert.Contains(warnings, w => w.Contains("nothing to identify"));
        Assert.Contains(warnings, w => w.Contains("requires names 'Gone'"));
        Assert.Contains(warnings, w => w.Contains("update_for names 'Gone-2.0'"));
    }
}
