using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.Core;
using Cimian.Core.Services;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// Mirrors the repo's icons directory down to the local icons directory so the
/// Managed Software Center GUI has real tiles instead of generated solid-color
/// fallbacks. Icons resolve as icon_name from the catalog when set, otherwise
/// "&lt;name&gt;.png". Uses conditional requests (If-Modified-Since) so steady-state
/// runs cost one 304 per icon, or no request at all when the catalog carries an
/// icon_hash that matches the local file; a missing repo icon (404) is silently skipped
/// and the GUI keeps its generated fallback.
/// </summary>
public class IconSyncService : IDisposable
{
    private const int MaxParallelDownloads = 4;

    private readonly HttpClient _httpClient;
    private readonly CimianConfig _config;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public IconSyncService(CimianConfig config, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CimianHttpClientFactory.CreateHttpClient(config, TimeSpan.FromSeconds(30));
    }

    /// <summary>For tests: where icons are kept.</summary>
    internal string IconsDir { get; init; } = CimianPaths.IconsDir;

    /// <summary>
    /// Disposes the client this service created. An injected client stays with its caller.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    /// <summary>
    /// Syncs the icons for the given catalog items. Never throws — icon sync is
    /// cosmetic and must not affect the run outcome.
    /// </summary>
    public async Task SyncAsync(IEnumerable<(string Name, CatalogItem? Catalog)> items, CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(IconsDir);

            // Items can share an icon file; any of them that carries a hash speaks for it.
            var iconFiles = items
                .Select(i => (File: ResolveIconFileName(i.Name, i.Catalog), Hash: i.Catalog?.IconHash))
                .Where(i => i.File != null)
                .GroupBy(i => i.File!, StringComparer.OrdinalIgnoreCase)
                .Select(g => (File: g.Key, Hash: g.Select(i => i.Hash).FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))))
                .ToList();

            if (iconFiles.Count == 0)
                return;

            int downloaded = 0, unchanged = 0, missing = 0, failed = 0;

            await Parallel.ForEachAsync(
                iconFiles,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDownloads, CancellationToken = cancellationToken },
                async (icon, ct) =>
                {
                    switch (await SyncOneAsync(icon.File, icon.Hash, ct))
                    {
                        case SyncResult.Downloaded: Interlocked.Increment(ref downloaded); break;
                        case SyncResult.Unchanged: Interlocked.Increment(ref unchanged); break;
                        case SyncResult.Missing: Interlocked.Increment(ref missing); break;
                        case SyncResult.Failed: Interlocked.Increment(ref failed); break;
                    }
                });

            if (downloaded > 0 || failed > 0)
                ConsoleLogger.Info($"Icon sync: {downloaded} downloaded, {unchanged} up-to-date, {missing} not in repo, {failed} failed");
            else
                ConsoleLogger.Detail($"    Icon sync: {unchanged} up-to-date, {missing} not in repo");
        }
        catch (OperationCanceledException)
        {
            // Run cancelled — partial icon sync is fine, the next run finishes it.
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Icon sync failed: {ex.Message}");
        }
    }

    /// <summary>The file this client asks the repo for.</summary>
    internal static string? ResolveIconFileName(string name, CatalogItem? catalog) =>
        IconFile.Resolve(name, catalog?.IconName);

    private enum SyncResult { Downloaded, Unchanged, Missing, Failed }

    private async Task<SyncResult> SyncOneAsync(string iconFile, string? expectedHash, CancellationToken cancellationToken)
    {
        var localPath = Path.Combine(IconsDir, iconFile);
        var url = $"{_config.SoftwareRepoURL.TrimEnd('/')}/icons/{Uri.EscapeDataString(iconFile)}";

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (File.Exists(localPath) && !string.IsNullOrWhiteSpace(expectedHash))
            {
                // The catalog says what the repo holds, so a match needs no request. A
                // mismatch is fetched whole: a replaced icon can carry an older date.
                if (string.Equals(IconFile.Hash(localPath), expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
                    return SyncResult.Unchanged;
            }
            else if (File.Exists(localPath))
            {
                request.Headers.IfModifiedSince = File.GetLastWriteTimeUtc(localPath);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
                return SyncResult.Unchanged;

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return SyncResult.Missing;

            if (!response.IsSuccessStatusCode)
            {
                ConsoleLogger.Detail($"    Icon fetch failed ({(int)response.StatusCode}): {iconFile}");
                return SyncResult.Failed;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0)
                return SyncResult.Missing;

            await File.WriteAllBytesAsync(localPath, bytes, cancellationToken);

            // Stamp the server's Last-Modified so the next If-Modified-Since matches.
            var lastModified = response.Content.Headers.LastModified;
            if (lastModified.HasValue)
            {
                File.SetLastWriteTimeUtc(localPath, lastModified.Value.UtcDateTime);
            }

            ConsoleLogger.Detail($"    Icon downloaded: {iconFile}");
            return SyncResult.Downloaded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Detail($"    Icon fetch failed: {iconFile} ({ex.Message})");
            return SyncResult.Failed;
        }
    }
}
