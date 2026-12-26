using System.Net;
using System.Reflection;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Services;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// A Self Service removal request is kept while a manifest could not be fetched: the one
/// that offers the item may be the one that failed.
/// </summary>
public class SelfServeFetchFailedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _item = "Gimp" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* Ignore cleanup errors */ }
    }

    private string SelfServePath => Path.Combine(_dir, "SelfServeManifest.yaml");

    private CimianConfig Config() => new()
    {
        SoftwareRepoURL = "https://repo.example.test/cimian",
        CatalogsPath = Path.Combine(_dir, "catalogs"),
        ManifestsPath = Path.Combine(_dir, "manifests"),
        CachePath = Path.Combine(_dir, "Cache"),
    };

    private sealed class Repo(string primary, HttpStatusCode include) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isPrimary = request.RequestUri!.ToString().EndsWith("PC01.yaml");
            return Task.FromResult(new HttpResponseMessage(isPrimary ? HttpStatusCode.OK : include)
            {
                Content = new StringContent(isPrimary ? primary : "name: extra\n")
            });
        }
    }

    private ManifestService Manifests(string primary, HttpStatusCode include) =>
        new(Config(), new HttpClient(new Repo(primary, include)))
        {
            CreateSelfServeManifestService = () => new SelfServiceManifestService(SelfServePath),
            SelfServiceDropDir = Path.Combine(_dir, "selfservice"),
        };

    private void Request() => File.WriteAllText(SelfServePath, $"managed_uninstalls:\n  - {_item}\n");

    private async Task<bool> StillRequested() =>
        (await new SelfServiceManifestService(SelfServePath).LoadAsync()).ManagedUninstalls.Contains(_item);

    private UpdateEngine Engine(ManifestService manifests)
    {
        var engine = new UpdateEngine(Config())
        {
            CreateSelfServeManifestService = () => new SelfServiceManifestService(SelfServePath)
        };
        typeof(UpdateEngine).GetField("_manifestService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(engine, manifests);
        return engine;
    }

    [Theory]
    [InlineData("included_manifests: [extra]\n")]
    [InlineData("included_manifests: [extra]\nmanaged_updates: [ITEM]\n")]
    public async Task FailedFetch_KeepsTheRemovalRequest(string primary)
    {
        Request();
        var manifests = Manifests(primary.Replace("ITEM", _item), HttpStatusCode.ServiceUnavailable);

        await manifests.LoadSpecificManifestAsync("PC01");
        await Engine(manifests).CleanUpSelfServeUninstallsAsync(new());

        Assert.True(manifests.FetchFailed);
        Assert.True(await StillRequested());
    }

    [Fact]
    public async Task EveryManifestFetched_DropsARequestForAnItemNotOffered()
    {
        Request();
        var manifests = Manifests("included_manifests: [extra]\n", HttpStatusCode.OK);

        await manifests.LoadSpecificManifestAsync("PC01");
        await Engine(manifests).CleanUpSelfServeUninstallsAsync(new());

        Assert.False(await StillRequested());
    }

    [Fact]
    public async Task FailedFetch_KeepsTheRemovalOfAnItemMissingFromTheCatalogs()
    {
        Request();
        var manifests = Manifests($"included_manifests: [extra]\noptional_installs: [{_item}]\n",
            HttpStatusCode.ServiceUnavailable);
        var items = await manifests.LoadSpecificManifestAsync("PC01");
        var engine = Engine(manifests);

        engine.IdentifyActions(items, new Dictionary<string, CatalogItem>());
        await engine.CleanUpSelfServeUninstallsAsync(new());

        Assert.True(await StillRequested());
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void DropFileRemoval_ForAnUnofferedItem_IsTakenInOnlyWhenAFetchFailed(bool fetchFailed, int expected)
    {
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "drop")).FullName;
        File.WriteAllText(Path.Combine(drop, "user.yaml"), $"requests:\n- item: {_item}\n  action: remove\n");
        var manifest = new SelfServiceManifest();

        SelfServiceRequests.Ingest(drop, manifest, new HashSet<string>(), new Dictionary<string, DateTime>(),
            DateTime.UtcNow, _ => { }, keepUnofferedRemovals: fetchFailed);

        Assert.Equal(expected, manifest.ManagedUninstalls.Count);
    }
}
