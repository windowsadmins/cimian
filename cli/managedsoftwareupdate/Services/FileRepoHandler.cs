using System.Net;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// Answers requests for a file:// repository in a local folder, so a repo can be tried out
/// without a web server. Only added when SoftwareRepoURL is such a folder; it reads nothing
/// outside it, and every other request goes on to the network.
/// </summary>
internal sealed class FileRepoHandler : DelegatingHandler
{
    private readonly string _root;

    private FileRepoHandler(string root, HttpMessageHandler inner) : base(inner) => _root = root;

    /// <summary>The folder a file:// repository URL names, or null for any other URL, a share included.</summary>
    internal static string? LocalFolder(string? repoUrl) =>
        Uri.TryCreate(repoUrl, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(uri.LocalPath)) + Path.DirectorySeparatorChar
            : null;

    internal static HttpMessageHandler Wrap(string? repoUrl, HttpMessageHandler inner) =>
        LocalFolder(repoUrl) is { } root ? new FileRepoHandler(root, inner) : inner;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsFile: true } uri)
            return base.SendAsync(request, cancellationToken);

        return Task.FromResult(Answer(request, uri));
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, Uri uri)
    {
        HttpResponseMessage Status(HttpStatusCode code) => new(code) { RequestMessage = request };

        if (uri.IsUnc || (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head))
            return Status(HttpStatusCode.Forbidden);

        var path = Path.GetFullPath(uri.LocalPath);
        if (!path.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            return Status(HttpStatusCode.Forbidden);

        var file = new FileInfo(path);
        if (!file.Exists)
            return Status(HttpStatusCode.NotFound);

        // Whole seconds, as an HTTP date carries them.
        var modified = new DateTimeOffset(file.LastWriteTimeUtc.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        if (request.Headers.IfModifiedSince >= modified)
            return Status(HttpStatusCode.NotModified);

        var response = Status(HttpStatusCode.OK);
        if (request.Method == HttpMethod.Head)
        {
            response.Content = new ByteArrayContent([]);
            response.Content.Headers.ContentLength = file.Length;
        }
        else
        {
            response.Content = new StreamContent(file.OpenRead());
        }
        response.Content.Headers.LastModified = modified;
        return response;
    }
}
