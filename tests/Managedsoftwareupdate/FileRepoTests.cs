using System.Net;
using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

public sealed class FileRepoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("filerepo-").FullName;

    public FileRepoTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "repo", "catalogs"));
        File.WriteAllText(Path.Combine(_root, "repo", "catalogs", "Testing.yaml"), "items: []");
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "secret");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string Repo => new Uri(Path.Combine(_root, "repo")).AbsoluteUri;

    private HttpClient Client() => CimianHttpClientFactory.CreateHttpClient(new CimianConfig { SoftwareRepoURL = Repo });

    [Fact]
    public async Task ServesFilesFromTheFolder()
    {
        using var client = Client();
        var url = $"{Repo}/catalogs/Testing.yaml";

        Assert.Equal("items: []", await client.GetStringAsync(url));

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Assert.Equal(9, head.Content.Headers.ContentLength);

        var again = new HttpRequestMessage(HttpMethod.Get, url);
        again.Headers.IfModifiedSince = head.Content.Headers.LastModified;
        using var unchanged = await client.SendAsync(again);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
    }

    [Theory]
    [InlineData("/../secret.txt", HttpStatusCode.Forbidden)]
    [InlineData("/%2E%2E/secret.txt", HttpStatusCode.Forbidden)]
    [InlineData("/catalogs/..%5C..%5Csecret.txt", HttpStatusCode.Forbidden)]
    [InlineData("/catalogs/Missing.yaml", HttpStatusCode.NotFound)]
    public async Task ReadsNothingOutsideTheFolder(string path, HttpStatusCode expected)
    {
        using var client = Client();

        using var response = await client.GetAsync(Repo + path);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("file://server/share/repo")]
    [InlineData("https://repo.example.com")]
    public void OnlyALocalFolderIsAFileRepo(string url) => Assert.Null(FileRepoHandler.LocalFolder(url));
}
