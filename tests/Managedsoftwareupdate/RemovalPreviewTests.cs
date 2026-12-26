using System.Security.Cryptography;
using System.Text;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Models;
using Cimian.Core.Services;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// InstallInfo.yaml says what a Self Service removal of each installed item would take with it,
/// or that it would be refused, for Managed Software Center to show before it queues one.
/// </summary>
public class RemovalPreviewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private readonly UpdateEngine _engine;
    private readonly List<ManifestItem> _manifest = new();
    private Dictionary<string, CatalogItem> _catalog = new();

    public RemovalPreviewTests()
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

    private CatalogItem Item(string name, bool installed = true)
    {
        var path = Path.Combine(_dir, name + ".txt");
        if (installed) File.WriteAllText(path, name);
        return new()
        {
            Name = name + _suffix,
            DisplayName = "Example " + name,
            Version = "2.0",
            Installer = new() { Type = "nopkg" },
            UninstallScript = "exit 0",
            // The checksum makes the install check, not only the removal check, find it.
            Installs = new()
            {
                new()
                {
                    Type = "file", Path = path,
                    Md5Checksum = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant()
                }
            }
        };
    }

    private void Catalog(params CatalogItem[] items) =>
        _catalog = items.ToDictionary(i => i.Name.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);

    private void Listed(CatalogItem item, string action, bool selfServe = false) =>
        _manifest.Add(new ManifestItem { Name = item.Name, Action = action, PromotedFromOptional = selfServe });

    private InstallInfoItem Record(CatalogItem item)
    {
        var info = _engine.BuildInstallInfo(_manifest, new(), new(), new(), _catalog);
        // Through YAML, as Managed Software Center reads it.
        var read = YamlUtils.DeserializeInstallInfo(YamlUtils.SerializeInstallInfo(info))!;
        return read.OptionalInstalls.Single(i => i.Name == item.Name);
    }

    [Fact]
    public void WhatRequiresOrUpdatesTheItem_IsNamedByDisplayName()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        var addon = Item("Addon");
        addon.Requires = new() { plugin.Name };
        var patch = Item("Patch");
        patch.UpdateFor = new() { app.Name };
        var absent = Item("Absent", installed: false);
        absent.Requires = new() { app.Name };
        Catalog(app, plugin, addon, patch, absent);
        Listed(app, "optional");

        var record = Record(app);

        Assert.Equal(new[] { "Example Addon", "Example Plugin", "Example Patch" }, record.RemovalAlsoRemoves);
        Assert.Null(record.RemovalBlocked);
        Assert.Null(record.RemovalNeededBy);
    }

    [Fact]
    public void NothingDependsOnIt_NothingIsWritten()
    {
        var app = Item("App");
        Catalog(app);
        Listed(app, "optional");

        var record = Record(app);

        Assert.Null(record.RemovalAlsoRemoves);
        Assert.Null(record.RemovalBlocked);
        Assert.Null(record.RemovalNeededBy);
    }

    [Fact]
    public void ItemTheUserChose_IsNotHeldByThatRequest()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(app, "install", selfServe: true);

        var record = Record(app);

        Assert.Equal(new[] { "Example Plugin" }, record.RemovalAlsoRemoves);
        Assert.Null(record.RemovalBlocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItemAnInstallNeeds_IsBlocked_AndNamesWhatNeedsIt(bool selfServe)
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        var suite = Item("Suite");
        suite.Requires = new() { plugin.Name };
        Catalog(app, plugin, suite);
        Listed(app, "optional");
        Listed(suite, "install", selfServe);

        var record = Record(app);

        Assert.True(record.RemovalBlocked);
        Assert.Equal(new[] { "Example Suite" }, record.RemovalNeededBy);
        Assert.Null(record.RemovalAlsoRemoves);
    }

    [Fact]
    public void DependentThatCannotBeRemoved_BlocksIt_AndIsNamed()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        var addon = Item("Addon");
        addon.Requires = new() { plugin.Name };
        addon.Uninstallable = false;
        Catalog(app, plugin, addon);
        Listed(app, "optional");

        var record = Record(app);

        Assert.True(record.RemovalBlocked);
        Assert.Equal(new[] { "Example Plugin", "Example Addon" }, record.RemovalNeededBy);
        Assert.Null(record.RemovalAlsoRemoves);
    }

    [Fact]
    public void PreviewAgreesWithWhatTheRemovalRunPlans()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(app, "optional");
        var preview = Record(app).RemovalAlsoRemoves!;

        _manifest.Clear();
        _manifest.Add(new ManifestItem { Name = app.Name, Action = "uninstall", PromotedFromOptional = true, IsSelfServeRemoval = true });
        var toUninstall = new List<CatalogItem> { app };
        _engine.PlanRemovals(_manifest, _catalog, new(), new(), toUninstall);

        Assert.Equal(toUninstall.Where(i => i != app).Select(i => i.DisplayName), preview);
    }
}
