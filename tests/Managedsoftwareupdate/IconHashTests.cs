using System.Net;
using Xunit;
using Cimian.CLI.Makecatalogs.Models;
using Cimian.CLI.Makecatalogs.Services;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.Tests.Managedsoftwareupdate;

[Collection(ConsoleOutputCollection.Name)]
public sealed class IconHashTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("iconhash-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Server : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("new"u8.ToArray()) });
        }
    }

    [Fact]
    public void MakecatalogsRecordsTheHashOnlyWhereTheRepoHasTheIcon()
    {
        Directory.CreateDirectory(Path.Combine(_root, "icons"));
        File.WriteAllText(Path.Combine(_root, "icons", "A.png"), "icon");
        var items = new List<PkgsInfo> { new() { Name = "A" }, new() { Name = "B", IconHash = "stale" } };

        new CatalogBuilder(_ => { }, _ => { }, _ => { }).StampIconHashes(_root, items);

        Assert.Equal(IconFile.Hash(Path.Combine(_root, "icons", "A.png")), items[0].IconHash);
        Assert.Null(items[1].IconHash);
    }

    [Fact]
    public async Task AMatchingHashAsksNothingAndAChangedOneFetchesWhole()
    {
        var local = Path.Combine(_root, "A.png");
        File.WriteAllText(local, "old");
        var server = new Server();
        using var http = new HttpClient(server);
        using var sync = new IconSyncService(new CimianConfig { SoftwareRepoURL = "https://repo.example.com" }, http) { IconsDir = _root };

        await sync.SyncAsync([("A", new CatalogItem { IconHash = IconFile.Hash(local) })]);
        Assert.Empty(server.Requests);

        await sync.SyncAsync([("A", new CatalogItem { IconHash = new string('0', 64) })]);
        Assert.Null(Assert.Single(server.Requests).Headers.IfModifiedSince);
        Assert.Equal("new", File.ReadAllText(local));
    }
}
