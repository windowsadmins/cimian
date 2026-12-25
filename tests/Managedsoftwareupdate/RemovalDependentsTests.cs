using System.Reflection;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Models;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// Removing an item also removes what is installed and requires it or updates it, as Munki
/// processRemoval does. Installed state comes from the real status check: a file on disk.
/// </summary>
public class RemovalDependentsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private readonly UpdateEngine _engine;
    private readonly List<CatalogItem> _toInstall = new();
    private readonly List<CatalogItem> _toUpdate = new();
    private readonly List<CatalogItem> _toUninstall = new();
    private readonly List<ManifestItem> _manifest = new();
    private Dictionary<string, CatalogItem> _catalog = new();

    public RemovalDependentsTests()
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

    private CatalogItem Item(string name, bool installed = true, string? uninstall = "exit 0")
    {
        var path = Path.Combine(_dir, name + ".txt");
        if (installed) File.WriteAllText(path, name);
        return new()
        {
            Name = name + _suffix,
            Version = "2.0",
            Installer = new() { Type = "nopkg" },
            UninstallScript = uninstall,
            Installs = new() { new() { Type = "file", Path = path } }
        };
    }

    private void Catalog(params CatalogItem[] items)
    {
        _catalog = items.ToDictionary(i => i.Name.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
        typeof(UpdateEngine).GetField("_catalogMap", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_engine, _catalog);
    }

    private ManifestItem Listed(CatalogItem item, string action, bool selfServe = false)
    {
        var entry = new ManifestItem
        {
            Name = item.Name, Action = action,
            PromotedFromOptional = selfServe, IsSelfServeRemoval = selfServe && action == "uninstall"
        };
        _manifest.Add(entry);
        return entry;
    }

    private void Remove(CatalogItem item)
    {
        Listed(item, "uninstall");
        _toUninstall.Add(item);
    }

    private void Plan() => _engine.PlanRemovals(_manifest, _catalog, _toInstall, _toUpdate, _toUninstall);

    private string[] Planned() => _toUninstall.Select(i => i.Name[..^_suffix.Length]).ToArray();

    private Task<List<ItemOutcome>> Run() =>
        (Task<List<ItemOutcome>>)typeof(UpdateEngine)
            .GetMethod("PerformUninstallsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_engine, new object[] { _toUninstall.ToList(), CancellationToken.None })!;

    private List<SessionPackageInfo> Report(IEnumerable<ItemOutcome>? outcomes = null) =>
        _engine.BuildSessionItems(_manifest, _toInstall, _toUpdate, _toUninstall, _catalog,
            (outcomes ?? Array.Empty<ItemOutcome>()).ToDictionary(o => o.Name.ToLowerInvariant()),
            new Dictionary<string, (string Reason, string? Cause, string? InstalledVersion, bool WasUpdate, bool PendingRestart)>());

    [Fact]
    public void InstalledDependents_AreRemovedFirst_AllTheWayDown()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        var addon = Item("Addon");
        addon.Requires = new() { plugin.Name };
        Catalog(app, plugin, addon);
        Remove(app);

        Plan();

        Assert.Equal(new[] { "Addon", "Plugin", "App" }, Planned());
    }

    [Fact]
    public void DependentThatIsNotInstalled_StaysOutOfTheRun()
    {
        var app = Item("App");
        var plugin = Item("Plugin", installed: false);
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Remove(app);

        Plan();

        Assert.Equal(new[] { "App" }, Planned());
    }

    [Theory]
    [InlineData("-2.0", true)]
    [InlineData("--2.0", true)]
    [InlineData("-1.0", false)]
    public void VersionedRequires_CountsOnlyForTheVersionBeingRemoved(string suffix, bool removed)
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name + suffix };
        Catalog(app, plugin);
        Remove(app);

        Plan();

        Assert.Equal(removed ? new[] { "Plugin", "App" } : new[] { "App" }, Planned());
    }

    [Fact]
    public void Updates_AreRemovedWithTheirBase_BeforeIt()
    {
        var app = Item("App");
        var patch = Item("Patch");
        patch.UpdateFor = new() { app.Name };
        var absent = Item("Absent", installed: false);
        absent.UpdateFor = new() { app.Name };
        Catalog(app, patch, absent);
        Remove(app);

        Plan();

        Assert.Equal(new[] { "Patch", "App" }, Planned());
    }

    [Fact]
    public void UpdateThatCannotBeRemoved_DoesNotKeepItsBase()
    {
        var app = Item("App");
        var patch = Item("Patch");
        patch.UpdateFor = new() { app.Name };
        patch.Uninstallable = false;
        Catalog(app, patch);
        Remove(app);

        Plan();

        Assert.Equal(new[] { "App" }, Planned());
    }

    [Fact]
    public void DependentThatIsNotUninstallable_KeepsTheItem_AndSaysWhy()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        plugin.Uninstallable = false;
        Catalog(app, plugin);
        Remove(app);

        Plan();

        Assert.Empty(_toUninstall);
        var reported = Assert.Single(Report());
        Assert.Equal("Warning", reported.Status);
        Assert.Contains(plugin.Name, reported.StatusReason);
        Assert.Equal(StatusReasonCode.RemovalBlocked, reported.StatusReasonCode);
    }

    [Theory]
    [InlineData("dependent")]
    [InlineData("item")]
    public void ItemHeldByAManagedInstall_IsNotRemoved(string listed)
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(plugin, "install");
        if (listed == "item") Listed(app, "install");
        Remove(app);

        Plan();

        Assert.Empty(_toUninstall);
    }

    [Theory]
    [InlineData("update", false)]
    [InlineData("install", true)]
    public void AdminRemoval_TakesDependentsThatAreOnlyUpdatedOrSelfServed(string action, bool selfServe)
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(plugin, action, selfServe);
        _toUpdate.Add(plugin);
        Remove(app);

        Plan();

        Assert.Equal(new[] { "Plugin", "App" }, Planned());
        Assert.Empty(_toUpdate);
    }

    [Fact]
    public void SelfServeRemoval_IsRefusedForWhatAnotherRequestRequires()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(plugin, "install", selfServe: true);
        Listed(app, "uninstall", selfServe: true);
        _toUninstall.Add(app);

        Plan();

        Assert.Empty(_toUninstall);
    }

    [Fact]
    public void AutomaticRemoval_KeepsWhatARequestedItemRequires()
    {
        var library = Item("Library");
        var app = Item("App");
        app.Requires = new() { library.Name };
        Catalog(app, library);
        Listed(app, "install", selfServe: true);
        _toUninstall.Add(library);

        Plan();

        Assert.Empty(_toUninstall);
    }

    [Fact]
    public void RequestedItemNeedingARemovedOne_IsNotInstalled()
    {
        var app = Item("App", installed: false);
        var plugin = Item("Plugin", installed: false);
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(app, "uninstall");
        Listed(plugin, "install", selfServe: true);
        _toInstall.Add(plugin);

        Plan();

        Assert.Empty(_toInstall);
    }

    [Fact]
    public void ItemsThatRequireEachOther_AreEachRemovedOnce()
    {
        var one = Item("One");
        var two = Item("Two");
        one.Requires = new() { two.Name };
        two.Requires = new() { one.Name };
        Catalog(one, two);
        Remove(one);

        Plan();

        Assert.Equal(new[] { "Two", "One" }, Planned());
    }

    [Fact]
    public async Task EachRemovedDependent_HasItsOwnOutcomeAndReason()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        var patch = Item("Patch");
        patch.UpdateFor = new() { app.Name };
        Catalog(app, plugin, patch);
        Remove(app);
        Plan();

        var outcomes = await Run();

        Assert.Equal(new[] { plugin.Name, patch.Name, app.Name }, outcomes.Select(o => o.Name));
        Assert.All(outcomes, o => Assert.True(o.Success));
        var report = Report(outcomes);
        var dependent = report.Single(i => i.Name == plugin.Name);
        Assert.Equal("Removed", dependent.Status);
        Assert.Equal($"Removed because it requires {app.Name}", dependent.StatusReason);
        Assert.Equal(StatusReasonCode.RemovedDependent, dependent.StatusReasonCode);
        var update = report.Single(i => i.Name == patch.Name);
        Assert.Equal($"Removed because it is an update for {app.Name}", update.StatusReason);
        Assert.Equal(StatusReasonCode.RemovedUpdate, update.StatusReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItemIsKept_WhenADependentOrUpdateFailsToUninstall(bool update)
    {
        var app = Item("App");
        var other = Item("Other", uninstall: "exit 1");
        if (update) other.UpdateFor = new() { app.Name };
        else other.Requires = new() { app.Name };
        Catalog(app, other);
        Remove(app);
        Plan();

        var outcomes = await Run();

        var kept = outcomes.Single(o => o.Name == app.Name);
        Assert.False(kept.Success);
        Assert.Contains(other.Name, kept.ErrorMessage);
    }

    [Fact]
    public void ItemWaits_WhenADependentIsDeferred()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Remove(app);
        Plan();
        var deferred = (Dictionary<string, (string Kind, string Reason, string ReasonCode)>)typeof(UpdateEngine)
            .GetField("_deferredByName", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_engine)!;
        deferred[plugin.Name] = ("uninstall", "Outside install window", StatusReasonCode.DeferredInstallWindow);
        _toUninstall.RemoveAll(i => i.Name == plugin.Name);

        _engine.DeferRemovalsWaitingOnDeferred(_toUninstall);

        Assert.Empty(_toUninstall);
        Assert.Contains(plugin.Name, deferred[app.Name].Reason);
    }

    private void FailManifestFetch()
    {
        var manifests = typeof(UpdateEngine).GetField("_manifestService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_engine)!;
        typeof(ManifestService).GetProperty(nameof(ManifestService.FetchFailed))!.SetValue(manifests, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterAFailedManifestFetch_NothingUnrequestedIsRemoved(bool update)
    {
        var app = Item("App");
        var other = Item("Other");
        if (update) other.UpdateFor = new() { app.Name };
        else other.Requires = new() { app.Name };
        Catalog(app, other);
        Remove(app);
        FailManifestFetch();

        Plan();

        Assert.Empty(_toUninstall);
        var reported = Assert.Single(Report());
        Assert.Equal(StatusReasonCode.RemovalBlocked, reported.StatusReasonCode);
        Assert.Contains("manifest could not be fetched", reported.StatusReason);
    }

    [Fact]
    public void AfterAFailedManifestFetch_RequestedDependentsStillGo()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Remove(app);
        Remove(plugin);
        FailManifestFetch();

        Plan();

        Assert.Equal(new[] { "Plugin", "App" }, Planned());
    }

    [Theory]
    [InlineData("os", true)]
    [InlineData("agent", true)]
    [InlineData("condition", true)]
    [InlineData("os", false)]
    public void MandatedItemThatIsNotEligibleHere_IsNeverTakenByAUserOrAutomaticRemoval(string filter, bool selfServe)
    {
        var app = Item("App");
        var mandated = Item("Mandated");
        mandated.Requires = new() { app.Name };
        if (filter == "os") mandated.MinimumOsVersion = "99.0";
        if (filter == "agent") mandated.MinimumCimianVersion = "9999.1.1";
        if (filter == "condition") mandated.InstallableConditionMet = false;
        Catalog(app, mandated);
        Listed(mandated, "install");
        if (selfServe) Listed(app, "uninstall", selfServe: true);
        _toUninstall.Add(app);

        Plan();

        Assert.Empty(_toUninstall);
    }

    [Fact]
    public void RefusedRemoval_TakesNoDependentWithIt()
    {
        var app = Item("App");
        var first = Item("Addon");
        first.Requires = new() { app.Name };
        var blocked = Item("Blocked");
        blocked.Requires = new() { app.Name };
        blocked.Uninstallable = false;
        Catalog(app, first, blocked);
        Remove(app);

        Plan();

        Assert.Empty(_toUninstall);
    }

    [Fact]
    public void RefusedRemoval_StillRemovesWhatWasAskedForItself()
    {
        var app = Item("App");
        var first = Item("Addon");
        first.Requires = new() { app.Name };
        var blocked = Item("Blocked");
        blocked.Requires = new() { app.Name };
        blocked.Uninstallable = false;
        Catalog(app, first, blocked);
        Remove(app);
        Remove(first);

        Plan();

        Assert.Equal(new[] { "Addon" }, Planned());
    }

    [Fact]
    public void RefusedUpdate_TakesNoDependentWithIt_AndItsBaseStillGoes()
    {
        var app = Item("App");
        var patch = Item("Patch");
        patch.UpdateFor = new() { app.Name };
        var onPatch = Item("Addon");
        onPatch.Requires = new() { patch.Name };
        var blocked = Item("Blocked");
        blocked.Requires = new() { patch.Name };
        blocked.Uninstallable = false;
        Catalog(app, patch, onPatch, blocked);
        Remove(app);

        Plan();

        Assert.Equal(new[] { "App" }, Planned());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterAFailedManifestFetch_UserRemovalsWaitForTheNextRun(bool withDependent)
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Listed(app, "uninstall", selfServe: true);
        _toUninstall.Add(app);
        if (withDependent)
        {
            Listed(plugin, "uninstall", selfServe: true);
            _toUninstall.Add(plugin);
        }
        FailManifestFetch();

        Plan();

        Assert.Empty(_toUninstall);
        Assert.Equal("Pending Removal", Report().Single(i => i.Name == app.Name).Status);
        var settled = (Dictionary<string, string>)typeof(UpdateEngine)
            .GetField("_settledSelfServeRemovals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_engine)!;
        Assert.Empty(settled);
    }

    [Fact]
    public void AfterAFailedManifestFetch_AUsersRequestDoesNotLetAnAdminRemovalTakeADependent()
    {
        var app = Item("App");
        var plugin = Item("Plugin");
        plugin.Requires = new() { app.Name };
        Catalog(app, plugin);
        Remove(app);
        Listed(plugin, "uninstall", selfServe: true);
        _toUninstall.Add(plugin);
        FailManifestFetch();

        Plan();

        Assert.Empty(_toUninstall);
    }
}
