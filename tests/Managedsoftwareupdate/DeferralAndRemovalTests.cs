using System.Reflection;
using Microsoft.Win32;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Models;
using Cimian.Core.Services;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

public class DeferralAndRemovalTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private readonly UpdateEngine _engine;

    public DeferralAndRemovalTests()
    {
        _engine = new UpdateEngine(
            new CimianConfig { CachePath = Path.Combine(_dir, "Cache") },
            new StatusService(managedInstallsEntryLookup: _ => false));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* Ignore cleanup errors */ }
    }

    /// <summary>Not on disk, and with no installer to download, so an attempt shows as a failed outcome.</summary>
    private CatalogItem Missing(string name) => new()
    {
        Name = name + _suffix,
        Version = "2.0",
        Installer = new() { Type = "exe" },
        Installs = new() { new() { Type = "file", Path = Path.Combine(_dir, name + ".missing") } }
    };

    private void SetCatalog(params CatalogItem[] items) =>
        typeof(UpdateEngine).GetField("_catalogMap", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_engine, items.ToDictionary(i => i.Name.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase));

    /// <summary>The state every deferral leaves behind: the item is out of the action lists and on record.</summary>
    private void Defer(CatalogItem item)
    {
        var deferred = (Dictionary<string, (string Kind, string Reason, string ReasonCode)>)typeof(UpdateEngine)
            .GetField("_deferredByName", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_engine)!;
        deferred[item.Name] = ("install", "Outside install window", StatusReasonCode.DeferredInstallWindow);
    }

    private Task<List<ItemOutcome>> Install(params CatalogItem[] items) =>
        (Task<List<ItemOutcome>>)typeof(UpdateEngine)
            .GetMethod("PerformInstallationsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_engine, new object[] { items.ToList(), CancellationToken.None })!;

    [Fact]
    public async Task DeferredItem_IsNotInstalledAsARequirement()
    {
        var dependency = Missing("Dep");
        var parent = Missing("Parent");
        parent.Requires = new() { dependency.Name };
        SetCatalog(parent, dependency);
        Defer(dependency);

        var outcomes = await Install(parent);

        Assert.DoesNotContain(outcomes, o => o.Name == dependency.Name);
    }

    [Fact]
    public async Task DeferredItem_IsNotInstalledAsAPatch()
    {
        var baseItem = new CatalogItem { Name = "Base" + _suffix, Version = "1.0", OnDemand = true, Installer = new() { Type = "nopkg" } };
        var patch = Missing("Patch");
        patch.UpdateFor = new() { baseItem.Name };
        SetCatalog(baseItem, patch);
        Defer(patch);

        var outcomes = await Install(baseItem);

        Assert.True(Assert.Single(outcomes).Success);
    }

    [Fact]
    public void ItemsNeedingADeferredItem_WaitAndSaySo()
    {
        var dependency = Missing("Dep");
        var middle = Missing("Middle");
        middle.Requires = new() { dependency.Name + "-2.0" };
        var parent = Missing("Parent");
        parent.Requires = new() { middle.Name };
        var other = Missing("Other");
        SetCatalog(parent, middle, dependency, other);
        Defer(dependency);
        var toInstall = new List<CatalogItem> { parent, other };
        var toUpdate = new List<CatalogItem> { middle };

        _engine.DeferDependentsOfDeferred(toInstall, toUpdate);

        Assert.Equal(other, Assert.Single(toInstall));
        Assert.Empty(toUpdate);
        var manifest = new List<ManifestItem> { new() { Name = parent.Name, Action = "install" } };
        var reported = Assert.Single(_engine.BuildSessionItems(manifest, toInstall, toUpdate, new List<CatalogItem>(),
            new Dictionary<string, CatalogItem> { [parent.Name.ToLowerInvariant()] = parent },
            new Dictionary<string, ItemOutcome>(),
            new Dictionary<string, (string Reason, string? Cause, string? InstalledVersion, bool WasUpdate, bool PendingRestart)>()));
        Assert.Contains($"Waiting on {middle.Name}", reported.StatusReason);
        Assert.Equal(StatusReasonCode.DependencyMissing, reported.StatusReasonCode);
    }

    private StatusCheckResult Removal(CatalogItem item) =>
        new StatusService().CheckUninstallStatus(item, _dir);

    private static readonly string SystemFile = Path.Combine(Environment.SystemDirectory, "notepad.exe");

    [Theory]
    [InlineData("installs-version")]
    [InlineData("installs-hash")]
    [InlineData("version-script")]
    [InlineData("managed-installs")]
    public void Removal_AppliesToAnOlderInstalledVersion(string detection)
    {
        var item = new CatalogItem { Name = "Older" + _suffix, Version = "999.0", Installer = new() { Type = "exe" } };
        switch (detection)
        {
            case "installs-version":
                item.Installs = new() { new() { Type = "file", Path = SystemFile, Version = "999.0" } };
                break;
            case "installs-hash":
                item.Installs = new() { new() { Type = "file", Path = SystemFile, Md5Checksum = new string('0', 32) } };
                break;
            case "version-script":
                item.VersionScript = "Write-Output '1.0'";
                break;
        }
        var receipt = $@"SOFTWARE\ManagedInstalls\{item.Name}";
        try
        {
            if (detection == "managed-installs")
            {
                using var key = Registry.LocalMachine.CreateSubKey(receipt);
                key.SetValue("Version", "1.0");
            }

            Assert.True(Removal(item).NeedsAction);
        }
        finally
        {
            Registry.LocalMachine.DeleteSubKeyTree(receipt, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Removal_OfAnOlderMsi_UsesTheInstalledProductCode()
    {
        const string catalogCode = "{11111111-1111-1111-1111-111111111111}";
        const string installedCode = "{22222222-2222-2222-2222-222222222222}";
        const string upgradeCode = "{33333333-3333-3333-3333-333333333333}";
        var item = new CatalogItem
        {
            Name = "OlderMsi",
            Version = "2.0",
            Installs = new() { new() { Type = "msi", ProductCode = catalogCode, UpgradeCode = upgradeCode } }
        };
        var installer = new InstallerService(new CimianConfig())
        {
            RelatedProducts = code => code == upgradeCode ? new[] { installedCode } : Array.Empty<string>()
        };

        Assert.Equal(new[] { installedCode }, installer.MsiProductCodesToRemove(item, catalogCode));
    }

    [Fact]
    public void InstallLoop_IsNotFlaggedForThreeDifferentVersions()
    {
        Assert.False(LoopDetected("1.0", "1.1", "1.2"));
        Assert.True(LoopDetected("1.0", "1.0", "1.0"));
    }

    private bool LoopDetected(params string[] versions)
    {
        var attempts = versions.Select((version, i) => new ItemAttempt
        {
            SessionId = $"2026-10-0{i + 1}-1200",
            Timestamp = $"2026-10-0{i + 1}T12:00:00Z",
            Action = "install",
            Status = "completed",
            Version = version
        }).ToList();
        var result = ((bool Detected, InstallLoopDetail? Details))typeof(DataExporter)
            .GetMethod("DetectInstallLoopEnhanced", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(new DataExporter(_dir), new object[] { attempts, "Pkg" })!;
        return result.Detected;
    }
}
