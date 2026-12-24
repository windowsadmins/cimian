using System.Net;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Models;
using Cimian.Core.Services;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// installable_condition: which item the client keeps from the catalogs, and what it does
/// with one whose condition this computer does not meet.
/// </summary>
public class InstallableConditionTests : IDisposable
{
    private const string Met = "hostname != \"no-such-computer\"";
    private const string NotMet = "hostname == \"no-such-computer\"";

    private readonly string _testDir;
    private readonly CimianConfig _config;
    private readonly UpdateEngine _engine;
    private readonly string _suffix = Guid.NewGuid().ToString("N");

    public InstallableConditionTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "CimianTests", "InstallableCondition", _suffix);
        Directory.CreateDirectory(_testDir);
        _config = new CimianConfig
        {
            SoftwareRepoURL = "https://repo.example.test/cimian",
            Catalogs = ["Production"],
            CatalogsPath = Path.Combine(_testDir, "catalogs"),
            CachePath = Path.Combine(_testDir, "Cache"),
        };
        Directory.CreateDirectory(_config.CachePath);
        _engine = new UpdateEngine(_config, new StatusService(managedInstallsEntryLookup: _ => false));
    }

    public void Dispose()
    {
        _engine.Dispose();
        try { Directory.Delete(_testDir, recursive: true); }
        catch { /* Ignore cleanup errors */ }
    }

    private sealed class CatalogHandler(string yaml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(yaml) });
    }

    private async Task<Dictionary<string, CatalogItem>> Load(string yaml, Func<string, bool> evaluate)
    {
        using var client = new HttpClient(new CatalogHandler(yaml));
        using var service = new CatalogService(_config, client);
        return await service.LoadCatalogsAsync(evaluate);
    }

    private const string TwoVersions = """
        items:
        - name: Driver
          version: "2.0"
          installable_condition: gpu
        - name: Driver
          version: "1.0"
        """;

    [Theory]
    [InlineData(true, "2.0")]
    [InlineData(false, "1.0")]
    public async Task LoadCatalogs_KeepsTheHighestVersionTheComputerMayInstall(bool conditionMet, string expected)
    {
        var item = (await Load(TwoVersions, _ => conditionMet))["driver"];

        Assert.Equal(expected, item.Version);
        Assert.True(item.InstallableConditionMet);
    }

    [Fact]
    public async Task LoadCatalogs_OrderInTheCatalogDoesNotMatter()
    {
        var items = await Load("""
            items:
            - name: Driver
              version: "1.0"
            - name: Driver
              version: "2.0"
              installable_condition: gpu
            """, _ => false);

        Assert.Equal("1.0", items["driver"].Version);
    }

    [Fact]
    public async Task LoadCatalogs_NoVersionFits_KeepsTheItemMarked()
    {
        var asked = new List<string>();
        var items = await Load("""
            items:
            - name: Driver
              version: "1.0"
              installable_condition: gpu
            - name: Driver
              version: "2.0"
              installable_condition: gpu
            """, condition => { asked.Add(condition); return false; });

        Assert.Equal("2.0", items["driver"].Version);
        Assert.False(items["driver"].InstallableConditionMet);
        Assert.Equal("gpu", Assert.Single(asked));
    }

    [Theory]
    [InlineData(Met, true)]
    [InlineData(NotMet, false)]
    [InlineData("hostname ==", false)]
    public void EvaluateCondition_ReadsTheFactsOfThisComputer(string condition, bool expected)
    {
        using var manifests = new ManifestService(_config);
        Assert.Equal(expected, manifests.EvaluateCondition(condition));
    }

    private CatalogItem Item(bool installed)
    {
        var name = "Item" + _suffix;
        var path = Path.Combine(_testDir, name);
        if (installed)
            File.WriteAllText(path, "build");
        return new CatalogItem
        {
            Name = name,
            Version = "2.0.0",
            InstallableCondition = NotMet,
            InstallableConditionMet = false,
            Installs = [new() { Type = "file", Path = path }],
        };
    }

    private (List<CatalogItem> ToInstall, List<SessionPackageInfo> Reported, InstallInfoFile Info) Run(CatalogItem item, ManifestItem entry)
    {
        var manifest = new List<ManifestItem> { entry };
        var catalog = new Dictionary<string, CatalogItem> { [item.Name.ToLowerInvariant()] = item };
        var (toInstall, toUpdate, toUninstall, _) = _engine.IdentifyActions(manifest, catalog);
        var reported = _engine.BuildSessionItems(manifest, toInstall, toUpdate, toUninstall, catalog,
            new Dictionary<string, ItemOutcome>(),
            new Dictionary<string, (string Reason, string? Cause, string? InstalledVersion, bool WasUpdate, bool PendingRestart)>());
        return (toInstall.Concat(toUpdate).ToList(), reported,
            _engine.BuildInstallInfo(manifest, toInstall, toUpdate, toUninstall, catalog));
    }

    [Theory]
    [InlineData("install", false)]
    [InlineData("install", true)]
    [InlineData("update", false)]
    [InlineData("optional", false)]
    public void NotMetAndNotInstalled_IsNotPlannedReportedOrOffered(string action, bool selfService)
    {
        var item = Item(installed: false);
        var (planned, reported, info) = Run(item, new ManifestItem
        {
            Name = item.Name, Action = action, SourceManifest = "test", PromotedFromOptional = selfService,
        });

        Assert.Empty(planned);
        Assert.Empty(reported);
        Assert.Empty(info.ManagedInstalls);
        Assert.Empty(info.OptionalInstalls);
        Assert.Empty(info.ProcessedInstalls);
    }

    [Fact]
    public void NotMetButInstalled_StaysListedAsInstalled()
    {
        var item = Item(installed: true);
        var (planned, reported, info) = Run(item, new ManifestItem { Name = item.Name, Action = "optional", SourceManifest = "test" });

        Assert.Empty(planned);
        Assert.Equal("Installed", Assert.Single(reported).Status);
        var offered = Assert.Single(info.OptionalInstalls);
        Assert.True(offered.Installed);
        Assert.False(offered.NeedsUpdate);
    }

    [Fact]
    public void MeetsInstallableCondition_GivesTheConditionAsTheReason()
    {
        Assert.False(UpdateEngine.MeetsInstallableCondition(Item(installed: false), out var reason, out var code));
        Assert.Contains(NotMet, reason);
        Assert.Equal(StatusReasonCode.InstallableConditionNotMet, code);
        Assert.True(UpdateEngine.MeetsInstallableCondition(new CatalogItem { Name = "Any" }, out _, out _));
    }
}
