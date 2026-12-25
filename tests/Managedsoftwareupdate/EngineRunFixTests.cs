using System.Net;
using System.Reflection;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

public class EngineRunFixTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* Ignore cleanup errors */ }
    }

    private CimianConfig Config() => new()
    {
        SoftwareRepoURL = "https://repo.example.test/cimian",
        CatalogsPath = Path.Combine(_dir, "catalogs"),
        ManifestsPath = Path.Combine(_dir, "manifests"),
        CachePath = Path.Combine(_dir, "Cache"),
    };

    private static void PreRunClean(UpdateEngine engine) =>
        typeof(UpdateEngine).GetMethod("CleanManifestsAndCatalogsPreRun", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(engine, null);

    [Fact]
    public void PreRunCleanup_KeepsTheCachedCatalogForTheFallback()
    {
        var config = Config();
        Directory.CreateDirectory(config.CatalogsPath);
        var cached = Path.Combine(config.CatalogsPath, "Production.yaml");
        File.WriteAllText(cached, "items: []\n");

        PreRunClean(new UpdateEngine(config) { TrustCachedCatalog = _ => true });

        Assert.True(File.Exists(cached));
    }

    [Fact]
    public void PreRunCleanup_DropsACatalogSomeoneElseCouldHaveWritten()
    {
        var config = Config();
        Directory.CreateDirectory(config.CatalogsPath);
        var cached = Path.Combine(config.CatalogsPath, "Production.yaml");
        File.WriteAllText(cached, "items: []\n");

        PreRunClean(new UpdateEngine(config) { TrustCachedCatalog = _ => false });

        Assert.False(File.Exists(cached));
    }

    private sealed class StubHandler(Func<string, (HttpStatusCode, string)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private CatalogService Catalogs(CimianConfig config, HttpStatusCode status, string body) =>
        new(config, new HttpClient(new StubHandler(_ => (status, body))));

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "<html>\n<body>Sign in: to continue</body>\n</html>\n")]
    public async Task FailedDownload_UsesThePreviousCopyAndKeepsUnlistedOnes(HttpStatusCode status, string body)
    {
        var config = Config();
        config.Catalogs = new() { "Production" };
        Directory.CreateDirectory(config.CatalogsPath);
        var cached = Path.Combine(config.CatalogsPath, "Production.yaml");
        var other = Path.Combine(config.CatalogsPath, "Testing.yaml");
        File.WriteAllText(cached, "items:\n- name: Z\n  version: '1.0'\n");
        File.WriteAllText(other, "items: []\n");

        var items = await Catalogs(config, status, body).LoadCatalogsAsync();

        Assert.Equal("z", Assert.Single(items).Key, ignoreCase: true);
        Assert.Contains("name: Z", File.ReadAllText(cached));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task SuccessfulDownload_ReplacesTheCopyAndDropsUnlistedCatalogs()
    {
        var config = Config();
        config.Catalogs = new() { "Production" };
        Directory.CreateDirectory(config.CatalogsPath);
        var other = Path.Combine(config.CatalogsPath, "Testing.yaml");
        File.WriteAllText(other, "items: []\n");

        await Catalogs(config, HttpStatusCode.OK, "items:\n- name: A\n  version: '1.0'\n").LoadCatalogsAsync();

        Assert.False(File.Exists(other));
        Assert.Equal("Production.yaml", Path.GetFileName(Assert.Single(Directory.GetFiles(config.CatalogsPath))));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task ManifestFetchFailure_IsReportedExceptFor404(HttpStatusCode status, bool failed)
    {
        var service = new ManifestService(Config(), new HttpClient(new StubHandler(_ => (status, ""))));

        await service.LoadSpecificManifestAsync("PC01");

        Assert.Equal(failed, service.FetchFailed);
    }

    private static Dictionary<string, CatalogItem> Catalog(params CatalogItem[] items) =>
        items.ToDictionary(i => i.Name.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Order_UpdateForItemListedFirst_InstallsAfterItsBaseItem()
    {
        var baseItem = new CatalogItem { Name = "Base", Version = "2.0" };
        var patch = new CatalogItem { Name = "Patch", Version = "1.0", UpdateFor = new() { "Base" } };

        var order = CatalogService.OrderByRequires(new[] { patch, baseItem }, Catalog(patch, baseItem));

        Assert.Equal(new[] { "Base", "Patch" }, order.Select(i => i.Name));
    }

    [Fact]
    public void Order_BaseItemThatRequiresItsUpdate_InstallsAfterIt()
    {
        var baseItem = new CatalogItem { Name = "Base", Version = "2.0", Requires = new() { "Patch" } };
        var patch = new CatalogItem { Name = "Patch", Version = "1.0", UpdateFor = new() { "Base" } };
        var catalog = Catalog(patch, baseItem);

        Assert.Equal(new[] { "Patch", "Base" },
            CatalogService.OrderByRequires(new[] { patch, baseItem }, catalog).Select(i => i.Name));
        Assert.Equal(new[] { "Patch", "Base" },
            CatalogService.OrderByRequires(new[] { baseItem, patch }, catalog).Select(i => i.Name));
    }

    [Fact]
    public void DiskSpace_UsesInstalledSizeWhenPresent()
    {
        const long mb = 1024 * 1024;
        var withSize = new CatalogItem { Name = "A", InstalledSize = 2048, Installer = new() { Size = 10 * mb } };
        var without = new CatalogItem { Name = "B", Installer = new() { Size = 10 * mb } };

        Assert.Equal((10 + 2 + 100) * mb, UpdateEngine.RequiredDiskBytes(withSize));
        Assert.Equal(20 * mb, UpdateEngine.RequiredDiskBytes(without));

        var huge = new CatalogItem { Name = "Huge", Version = "1.0", InstalledSize = long.MaxValue, Installer = new() { Size = 1024 } };
        var toInstall = new List<CatalogItem> { huge };
        new UpdateEngine(Config()).DeferForDiskSpace(toInstall, new List<CatalogItem>());

        Assert.Empty(toInstall);
    }

    [Fact]
    public void DiskSpace_DefersOnlyWhatDoesNotFit()
    {
        var huge = new CatalogItem { Name = "Huge", Version = "1.0", Installer = new() { Size = long.MaxValue / 4 } };
        var small = new CatalogItem { Name = "Small", Version = "1.0", Installer = new() { Size = 1024 } };
        var unsized = new CatalogItem { Name = "Unsized", Version = "1.0" };
        var toInstall = new List<CatalogItem> { huge, small };
        var toUpdate = new List<CatalogItem> { unsized };

        new UpdateEngine(Config()).DeferForDiskSpace(toInstall, toUpdate);

        Assert.Equal("Small", Assert.Single(toInstall).Name);
        Assert.Equal("Unsized", Assert.Single(toUpdate).Name);
    }
}
