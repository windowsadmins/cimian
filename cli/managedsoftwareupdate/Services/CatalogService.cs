using System.Net.Http.Headers;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.Core;
using Cimian.Core.Services;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// Service for loading and managing catalogs
/// Migrated from Go pkg/catalog
/// </summary>
public class CatalogService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly CimianConfig _config;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public CatalogService(CimianConfig config, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CimianHttpClientFactory.CreateHttpClient(config);
    }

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

    // Set when a catalog download fails this run.
    private bool _downloadFailed;

    /// <summary>
    /// Downloads and loads all configured catalogs, keeping one item per name: the highest
    /// version whose installable_condition this computer meets. When it meets none, the
    /// highest version is kept with InstallableConditionMet false, so an item that is already
    /// installed can still be removed.
    /// </summary>
    /// <param name="evaluateCondition">Evaluates an installable_condition; it is asked once per
    /// distinct condition. Without it, conditions are not looked at.</param>
    public async Task<Dictionary<string, CatalogItem>> LoadCatalogsAsync(Func<string, bool>? evaluateCondition = null)
    {
        var conditionResults = new Dictionary<string, bool>(StringComparer.Ordinal);
        var items = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var catalogs = _config.Catalogs.Count > 0 ? _config.Catalogs : new List<string> { "Production" };
        var sysArch = GetSystemArchitecture();
        ConsoleLogger.Info($"    Loading catalogs catalogCount: {catalogs.Count} systemArch: {sysArch}");

        foreach (var catalogName in catalogs)
        {
            ConsoleLogger.Info($"    Downloading catalog: {catalogName}");
            var catalogItems = await DownloadCatalogAsync(catalogName);
            ConsoleLogger.Info($"    Downloaded catalog: {catalogName} itemCount: {catalogItems.Count}");
            foreach (var item in catalogItems)
            {
                // Filter by architecture first (Go parity)
                if (!SupportsArchitecture(item, sysArch))
                {
                    ConsoleLogger.Debug($"Skipping item (arch mismatch) item: {item.Name} arch: {string.Join(",", item.SupportedArch ?? new List<string>())} sysArch: {sysArch}");
                    continue;
                }

                if (evaluateCondition != null && !string.IsNullOrWhiteSpace(item.InstallableCondition))
                {
                    if (!conditionResults.TryGetValue(item.InstallableCondition, out var met))
                    {
                        met = evaluateCondition(item.InstallableCondition);
                        conditionResults[item.InstallableCondition] = met;
                    }
                    item.InstallableConditionMet = met;
                    if (!met)
                        ConsoleLogger.Debug($"installable_condition not met item: {item.Name} version: {item.Version} condition: {item.InstallableCondition}");
                }
                
                var key = item.Name.ToLowerInvariant();
                // Keep highest version if duplicate
                if (!items.TryGetValue(key, out var kept) || IsPreferred(item, kept))
                {
                    if (items.ContainsKey(key))
                    {
                        ConsoleLogger.Debug($"Replaced catalog item name: {item.Name} oldVersion: {items[key].Version} newVersion: {item.Version}");
                    }
                    else
                    {
                        ConsoleLogger.Debug($"Added catalog item name: {item.Name} version: {item.Version} arch: {string.Join(" ", item.SupportedArch ?? new List<string>())}");
                    }
                    items[key] = item;
                }
                else
                {
                    ConsoleLogger.Debug($"Kept existing catalog item name: {item.Name} existingVersion: {items[key].Version} skippedVersion: {item.Version}");
                }
            }
        }

        // The reports read every cached catalog, so one that is no longer configured goes.
        // Kept while any download fails: it may be all there is.
        if (!_downloadFailed)
            RemoveUnlistedCachedCatalogs(catalogs);

        return items;
    }

    private void RemoveUnlistedCachedCatalogs(List<string> catalogs)
    {
        if (!Directory.Exists(_config.CatalogsPath)) return;
        var listed = catalogs
            .Select(c => Path.GetFullPath(Path.Combine(_config.CatalogsPath, RepoPaths.CatalogFileName(c, RepoFormat.Yaml))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.GetFiles(_config.CatalogsPath, "*.yaml"))
        {
            if (listed.Contains(Path.GetFullPath(file))) continue;
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleLogger.Debug($"Could not remove unused cached catalog {file}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Whether an item replaces the one of the same name kept so far: an item this computer
    /// may install comes before one it may not, then the higher version wins.
    /// </summary>
    internal static bool IsPreferred(CatalogItem candidate, CatalogItem kept) =>
        candidate.InstallableConditionMet == kept.InstallableConditionMet
            ? CompareVersions(candidate.Version, kept.Version) > 0
            : candidate.InstallableConditionMet;

    /// <summary>
    /// Downloads a specific catalog from the server
    /// </summary>
    public async Task<List<CatalogItem>> DownloadCatalogAsync(string catalogName)
    {
        var items = new List<CatalogItem>();
        // The address and the parser follow the repository's format; the cache is
        // always YAML (cimistatus and the reports read it).
        var catalogUrl = $"{_config.SoftwareRepoURL.TrimEnd('/')}/catalogs/{RepoPaths.CatalogFileName(catalogName, _config.RepositoryFormat)}";
        var localPath = Path.Combine(_config.CatalogsPath, RepoPaths.CatalogFileName(catalogName, RepoFormat.Yaml));
        ConsoleLogger.Debug($"Starting download url: {catalogUrl} destination: {localPath}");

        try
        {
            var response = await _httpClient.GetAsync(catalogUrl);
            if (response.IsSuccessStatusCode)
            {
                var content = YamlUtils.AsYaml(await response.Content.ReadAsStringAsync(), RepoFileKind.Catalog, _config.RepositoryFormat);
                ConsoleLogger.Debug($"Download completed to temp file tempFile: {localPath}.downloading size: {content.Length}");
                
                // Save locally
                var dir = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                // Parsed before it is saved, so a bad response never replaces the cached copy.
                items = ParseCatalog(content, out var parsed);
                if (!parsed)
                    throw new InvalidDataException("the response is not a catalog");

                var downloadPath = localPath + ".downloading";
                await File.WriteAllTextAsync(downloadPath, content);
                File.Move(downloadPath, localPath, overwrite: true);
                ConsoleLogger.Debug($"File saved successfully file: {localPath} size: {content.Length}");
                ConsoleLogger.Debug($"Download completed successfully file: {localPath}");
                ConsoleLogger.Debug($"Downloaded catalog: {catalogName}");
            }
            else
            {
                ConsoleLogger.Warn($"Failed to download catalog {catalogName}: {response.StatusCode}");
                // Try to load from local cache
                ConsoleLogger.Info($"    Falling back to local cache: {localPath}");
                _downloadFailed = true;
                items = LoadLocalCatalog(localPath);
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Error downloading catalog {catalogName}: {ex.Message}");
            // Try to load from local cache
            ConsoleLogger.Info($"    Falling back to local cache: {localPath}");
            _downloadFailed = true;
            items = LoadLocalCatalog(localPath);
        }

        return items;
    }

    /// <summary>
    /// Loads catalog from local file
    /// </summary>
    public List<CatalogItem> LoadLocalCatalog(string path) =>
        LoadLocalCatalog(path, requireTrusted: ManagedInstallsSecurity.IsUnder(path, CimianPaths.ManagedInstallsRoot));

    /// <summary>
    /// Loads a catalog from disk. With <paramref name="requireTrusted"/>, a file that anyone
    /// but SYSTEM or Administrators could have written is ignored.
    /// </summary>
    internal List<CatalogItem> LoadLocalCatalog(string path, bool requireTrusted)
    {
        if (!File.Exists(path))
        {
            ConsoleLogger.Debug($"    Local catalog not found: {path}");
            return new List<CatalogItem>();
        }

        if (requireTrusted && !ManagedInstallsSecurity.IsSafeToExecute(path, out var reason))
        {
            ConsoleLogger.Warn($"Ignoring local catalog {path}: {reason}");
            return new List<CatalogItem>();
        }

        // Held open by someone: stop this run rather than carry on with an empty catalog.
        if (!ManagedInstallsSecurity.TryProbeRead(path, out var unreadable))
        {
            throw new CatalogUnavailableException($"Catalog {unreadable}. Skipping this run; the next one will retry.");
        }

        try
        {
            ConsoleLogger.Debug($"    Loading local catalog: {path}");
            var yaml = File.ReadAllText(path);
            var items = ParseCatalog(yaml);
            ConsoleLogger.Debug($"    Loaded local catalog itemCount: {items.Count}");
            return items;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Failed to load local catalog {path}: {ex.Message}");
            return new List<CatalogItem>();
        }
    }

    /// <summary>
    /// Loads all local catalog items from the catalogs directory
    /// </summary>
    public Dictionary<string, CatalogItem> LoadLocalCatalogItems()
    {
        var items = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var catalogsPath = _config.CatalogsPath;

        if (!Directory.Exists(catalogsPath))
        {
            return items;
        }

        var sysArch = GetSystemArchitecture();

        foreach (var file in Directory.GetFiles(catalogsPath, "*.yaml"))
        {
            var catalogItems = LoadLocalCatalog(file);
            foreach (var item in catalogItems)
            {
                // Filter by architecture
                if (!SupportsArchitecture(item, sysArch))
                {
                    continue;
                }

                var key = item.Name.ToLowerInvariant();
                // Go parity: Keep highest version (Go uses DeduplicateCatalogItems which picks highest version)
                if (!items.ContainsKey(key) || 
                    CompareVersions(item.Version, items[key].Version) > 0)
                {
                    items[key] = item;
                }
            }
        }

        return items;
    }

    private List<CatalogItem> ParseCatalog(string yaml) => ParseCatalog(yaml, out _);

    private List<CatalogItem> ParseCatalog(string yaml, out bool parsed)
    {
        var result = DeserializeCatalog(yaml);
        parsed = result != null;
        var items = result ?? new List<CatalogItem>();
        foreach (var item in items)
        {
            item.NormalizeMunkiInstallerKeys();
        }
        return items;
    }

    private static List<CatalogItem>? DeserializeCatalog(string yaml)
    {
        try
        {
            // Route through the canonical Cimian deserializer (no naming convention):
            // it preserves explicit YamlMember aliases like `OnDemand`, which the old
            // UnderscoredNamingConvention silently rewrote to `on_demand` and dropped.
            var wrapper = YamlUtils.Deserializer.Deserialize<CatalogWrapper>(yaml);
            return wrapper?.Items ?? new List<CatalogItem>();
        }
        catch
        {
            // Try parsing as a list directly
            try
            {
                return YamlUtils.Deserializer.Deserialize<List<CatalogItem>>(yaml) ?? new List<CatalogItem>();
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Gets the system architecture
    /// </summary>
    public static string GetSystemArchitecture()
    {
        var arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
        return arch?.ToLowerInvariant() switch
        {
            "amd64" => "x64",
            "x86" => "x86",
            "arm64" => "arm64",
            "arm" => "arm",
            _ => "x64"
        };
    }

    /// <summary>
    /// Checks if an item supports the given architecture
    /// </summary>
    public static bool SupportsArchitecture(CatalogItem item, string architecture)
    {
        if (item.SupportedArch.Count == 0)
        {
            return true; // No restriction means all architectures
        }

        var normalizedArch = architecture.ToLowerInvariant() switch
        {
            "amd64" => "x64",
            "x86_64" => "x64",
            _ => architecture.ToLowerInvariant()
        };

        return item.SupportedArch.Any(a => 
            a.Equals(normalizedArch, StringComparison.OrdinalIgnoreCase) ||
            a.Equals("amd64", StringComparison.OrdinalIgnoreCase) && normalizedArch == "x64" ||
            a.Equals("x86_64", StringComparison.OrdinalIgnoreCase) && normalizedArch == "x64");
    }

    /// <summary>
    /// Compares two version strings
    /// Returns: -1 if v1 < v2, 0 if v1 == v2, 1 if v1 > v2
    /// Normalizes version strings before comparison to handle formats like:
    ///   "5.2.3 (git 68d178c)" → "5.2.3"
    ///   "2025, 0, 408, 54890" → "2025.0.408.54890"
    ///   "InternalName" → unparseable, returns 0 (equal) to avoid false positives
    /// </summary>
    public static int CompareVersions(string v1, string v2)
    {
        if (v1 == v2) return 0;
        if (string.IsNullOrEmpty(v1)) return -1;
        if (string.IsNullOrEmpty(v2)) return 1;

        // Normalize both versions before comparison
        var norm1 = NormalizeVersionString(v1);
        var norm2 = NormalizeVersionString(v2);

        // If either version normalized to empty/null, it was unparseable — treat as equal
        if (string.IsNullOrEmpty(norm1) || string.IsNullOrEmpty(norm2))
            return 0;

        // Quick equality check after normalization
        if (norm1 == norm2) return 0;

        var parts1 = norm1.Split('.');
        var parts2 = norm2.Split('.');

        var maxLen = Math.Max(parts1.Length, parts2.Length);

        for (int i = 0; i < maxLen; i++)
        {
            var p1 = i < parts1.Length ? ParseVersionPart(parts1[i]) : 0;
            var p2 = i < parts2.Length ? ParseVersionPart(parts2[i]) : 0;

            if (p1 < p2) return -1;
            if (p1 > p2) return 1;
        }

        return 0;
    }

    /// <summary>
    /// Normalizes a version string to a canonical dot-separated numeric format.
    /// Handles: parenthetical metadata, comma-separated versions, non-version strings.
    /// Returns null if the string is not a recognizable version.
    /// </summary>
    private static string? NormalizeVersionString(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        var v = version.Trim();

        // Strip everything from first parenthesis onward: "5.2.3 (git 68d178c)" → "5.2.3"
        var parenIndex = v.IndexOf('(');
        if (parenIndex > 0)
            v = v[..parenIndex].Trim();

        // Replace comma+optional space with dot: "2025, 0, 408, 54890" → "2025.0.408.54890"
        v = System.Text.RegularExpressions.Regex.Replace(v, @",\s*", ".");

        // Now split and validate — each part should be numeric or a known prerelease tag
        var parts = v.Split('.', '-', '_');
        var validParts = new System.Collections.Generic.List<string>();
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;
            // Accept numeric parts
            if (int.TryParse(trimmed, out _))
            {
                validParts.Add(trimmed);
                continue;
            }
            // Accept known prerelease tags
            var lower = trimmed.ToLowerInvariant();
            if (lower.StartsWith("alpha") || lower.StartsWith("beta") || lower.StartsWith("rc") || lower.StartsWith("release"))
            {
                validParts.Add(trimmed);
                continue;
            }
            // Non-numeric, non-tag part — stop here (trailing metadata)
            break;
        }

        // If no valid parts found, this isn't a recognizable version
        if (validParts.Count == 0)
            return null;

        return ExpandBuildTimestamp(validParts);
    }

    /// <summary>
    /// cimipkg encodes a build timestamp two ways: the pkgsinfo/registry form
    /// YYYY.MM.DD.HHMM and the MSI ProductVersion form yy.M.ddHH (three parts,
    /// each field limited by Windows Installer). Compared element-wise the
    /// compressed form always loses to the full form, so an April build with
    /// DisplayVersion 2026.04.28.1212 outranked the catalog's 26.8.1712 and the
    /// August package never installed. Expand the compressed form to the full
    /// form when it can only be a timestamp; the mapping is monotonic, so pairs
    /// that were already the same encoding keep their order.
    /// </summary>
    private static string ExpandBuildTimestamp(System.Collections.Generic.List<string> parts)
    {
        if (parts.Count == 3
            && int.TryParse(parts[0], out var yy) && yy >= 20 && yy <= 99
            && int.TryParse(parts[1], out var month) && month >= 1 && month <= 12
            && parts[2].Length >= 3 && parts[2].Length <= 4
            && int.TryParse(parts[2], out var ddhh))
        {
            var day = ddhh / 100;
            var hour = ddhh % 100;
            if (day >= 1 && day <= 31 && hour <= 23)
            {
                return $"{2000 + yy}.{month:D2}.{day:D2}.{hour:D2}00";
            }
        }
        return string.Join(".", parts);
    }

    private static int ParseVersionPart(string part)
    {
        // Try to parse as integer
        if (int.TryParse(part, out var value))
        {
            return value;
        }

        // Handle prerelease tags
        var lowerPart = part.ToLowerInvariant();
        if (lowerPart.StartsWith("alpha")) return -3;
        if (lowerPart.StartsWith("beta")) return -2;
        if (lowerPart.StartsWith("rc")) return -1;
        if (lowerPart.StartsWith("release")) return 0;

        return 0;
    }

    /// <summary>
    /// Finds a catalog item by name
    /// </summary>
    public CatalogItem? FindItem(Dictionary<string, CatalogItem> catalog, string name)
    {
        var key = name.ToLowerInvariant();
        return catalog.TryGetValue(key, out var item) ? item : null;
    }

    /// <summary>
    /// Gets the full catalog map organized by version priority
    /// </summary>
    public Dictionary<int, Dictionary<string, CatalogItem>> GetFullCatalogMap()
    {
        var result = new Dictionary<int, Dictionary<string, CatalogItem>>();
        var localItems = LoadLocalCatalogItems();

        // Priority 0 = highest (Production)
        result[0] = localItems;

        return result;
    }

    #region Dependency Processing (Go parity: pkg/catalog/catalog.go)

    /// <summary>
    /// Searches for items that declare they are updates for the given item name.
    /// This handles updates that aren't simply later versions of the same item.
    /// For example, AdobeCameraRaw is an update for Adobe Photoshop.
    /// Migrated from Go: catalog.LookForUpdates() - catalog.go lines 181-207
    /// </summary>
    /// <param name="itemName">The item name to find updates for</param>
    /// <param name="catalog">The loaded catalog dictionary</param>
    /// <returns>List of catalog item names that are updates for the given item</returns>
    public static List<string> LookForUpdates(string itemName, Dictionary<string, CatalogItem> catalog)
    {
        var updateList = new List<string>();

        foreach (var kvp in catalog)
        {
            var catalogItem = kvp.Value;
            if (catalogItem.UpdateFor != null && catalogItem.UpdateFor.Count > 0)
            {
                foreach (var updateForItem in catalogItem.UpdateFor)
                {
                    if (string.Equals(updateForItem, itemName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!updateList.Contains(catalogItem.Name, StringComparer.OrdinalIgnoreCase))
                        {
                            updateList.Add(catalogItem.Name);
                        }
                    }
                }
            }
        }

        return updateList;
    }

    /// <summary>
    /// Searches for updates for a specific version of an item.
    /// Since these can appear in manifests as item-version or item--version, we search for both.
    /// Migrated from Go: catalog.LookForUpdatesForVersion() - catalog.go lines 209-222
    /// </summary>
    public static List<string> LookForUpdatesForVersion(string itemName, string itemVersion, Dictionary<string, CatalogItem> catalog)
    {
        var nameAndVersion = $"{itemName}-{itemVersion}";
        var altNameAndVersion = $"{itemName}--{itemVersion}";

        var updateList = LookForUpdates(nameAndVersion, catalog);
        updateList.AddRange(LookForUpdates(altNameAndVersion, catalog));

        // Remove duplicates
        return updateList.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Checks if all required dependencies for an item are installed or scheduled for install.
    /// Migrated from Go: catalog.CheckDependencies() - catalog.go lines 224-290
    /// </summary>
    /// <param name="item">The catalog item to check dependencies for</param>
    /// <param name="installedItems">List of currently installed item names</param>
    /// <param name="scheduledItems">List of items scheduled for installation</param>
    /// <returns>List of missing dependencies that need to be installed</returns>
    public static List<string> CheckDependencies(CatalogItem item, List<string> installedItems, List<string> scheduledItems)
    {
        if (item.Requires == null || item.Requires.Count == 0)
        {
            return new List<string>();
        }

        var missingDeps = new List<string>();
        var allAvailableItems = installedItems.Concat(scheduledItems).ToList();

        foreach (var reqItem in item.Requires)
        {
            var (reqName, reqVersion) = SplitNameAndVersion(reqItem);

            var satisfied = false;
            foreach (var availableItem in allAvailableItems)
            {
                var (availableName, availableVersion) = SplitNameAndVersion(availableItem);

                // Check if names match (case-insensitive)
                if (string.Equals(availableName, reqName, StringComparison.OrdinalIgnoreCase))
                {
                    // If no specific version required, any version satisfies
                    if (string.IsNullOrEmpty(reqVersion))
                    {
                        satisfied = true;
                        break;
                    }

                    // If specific version required, check if it matches
                    if (!string.IsNullOrEmpty(reqVersion) && !string.IsNullOrEmpty(availableVersion))
                    {
                        // Simple exact version match for now
                        if (string.Equals(availableVersion, reqVersion, StringComparison.OrdinalIgnoreCase))
                        {
                            satisfied = true;
                            break;
                        }
                    }
                    else if (!string.IsNullOrEmpty(reqVersion) && string.IsNullOrEmpty(availableVersion))
                    {
                        // Required version specified but available item has no version
                        // Assume satisfied if name matches (Go parity)
                        satisfied = true;
                        break;
                    }
                }
            }

            if (!satisfied)
            {
                missingDeps.Add(reqItem);
            }
        }

        return missingDeps;
    }

    /// <summary>
    /// Walks both <c>requires</c> (parent → declared deps) and <c>update_for</c>
    /// (other catalog items targeting parent as their update target) starting from
    /// the seed names, and returns the transitive closure of dependency names —
    /// seeds excluded, order preserved, duplicates removed.
    /// </summary>
    /// <remarks>
    /// This is the classification-phase counterpart to the per-install dependency
    /// walk in <c>ProcessInstallWithDependenciesAsync</c>. It does not look at
    /// install state — it just expands the dependency graph from the catalog so
    /// the caller can status-check each dep independently of whether the seed
    /// items themselves need action. Unknown names (not in <paramref name="catalog"/>)
    /// are skipped silently. Cycles terminate because each node is visited once.
    /// </remarks>
    /// <param name="seedNames">Items whose dependency graph should be expanded.</param>
    /// <param name="catalog">Loaded catalog keyed by lowercase name.</param>
    /// <returns>Dependency names not present in the seed set.</returns>
    public static List<string> BuildDependencyClosure(
        IEnumerable<string> seedNames,
        Dictionary<string, CatalogItem> catalog)
    {
        var seeds = seedNames?.ToList() ?? new List<string>();
        var visited = new HashSet<string>(
            seeds.Select(n => n.ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        var deps = new List<string>();
        var queue = new Queue<string>(seeds);

        // Pre-index update_for once (target name → catalog items that update it)
        // so the BFS doesn't rescan the whole catalog per node.
        var updateForIndex = BuildUpdateForIndex(catalog);

        while (queue.Count > 0)
        {
            var name = queue.Dequeue();

            // update_for direction: catalog items whose UpdateFor lists this name
            if (updateForIndex.TryGetValue(name.ToLowerInvariant(), out var updaters))
            {
                foreach (var updateName in updaters)
                {
                    if (visited.Add(updateName.ToLowerInvariant()))
                    {
                        deps.Add(updateName);
                        queue.Enqueue(updateName);
                    }
                }
            }

            // requires direction: deps declared by this catalog item
            if (catalog.TryGetValue(name.ToLowerInvariant(), out var item)
                && item.Requires != null)
            {
                foreach (var reqEntry in item.Requires)
                {
                    var (reqName, _) = SplitNameAndVersion(reqEntry);
                    if (string.IsNullOrEmpty(reqName)) continue;
                    if (!catalog.TryGetValue(reqName.ToLowerInvariant(), out var depItem)) continue;
                    if (visited.Add(depItem.Name.ToLowerInvariant()))
                    {
                        deps.Add(depItem.Name);
                        queue.Enqueue(depItem.Name);
                    }
                }
            }
        }

        return deps;
    }

    /// <summary>
    /// Orders a run's install list so that every item stands after the items it
    /// <c>requires</c>, directly or through other catalog items, and after the items
    /// in the run that it is <c>update_for</c>. Where the two disagree, requires wins.
    /// </summary>
    /// <remarks>
    /// The order is otherwise the one given: an item moves only as far forward
    /// as a dependant needs it to. Requirements are followed through
    /// <paramref name="catalog"/>, so an item is still placed after a
    /// requirement of a requirement when the one in between is not part of the
    /// run. A cycle in <c>requires</c> cannot be ordered; the edge that closes
    /// it is ignored, so the walk terminates and every item is returned once.
    /// </remarks>
    /// <param name="items">The run's install list.</param>
    /// <param name="catalog">Loaded catalog keyed by lowercase name.</param>
    /// <returns>The same items, requirements first.</returns>
    public static List<CatalogItem> OrderByRequires(
        IEnumerable<CatalogItem> items,
        Dictionary<string, CatalogItem> catalog)
    {
        var runItems = items.ToList();
        var inRun = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in runItems)
        {
            inRun.TryAdd(item.Name, item);
        }

        var ordered = new List<CatalogItem>(runItems.Count);
        // Every name the walk has entered. A name met again is either already
        // placed or still open further up the walk, which is a cycle.
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string name, CatalogItem? node)
        {
            if (!visited.Add(name)) return;

            if (node?.Requires != null)
            {
                foreach (var reqEntry in node.Requires)
                {
                    var (reqName, _) = SplitNameAndVersion(reqEntry);
                    if (string.IsNullOrEmpty(reqName)) continue;

                    if (!inRun.TryGetValue(reqName, out var reqItem))
                    {
                        catalog.TryGetValue(reqName.ToLowerInvariant(), out reqItem);
                    }
                    Visit(reqItem?.Name ?? reqName, reqItem);
                }
            }

            if (node?.UpdateFor != null)
            {
                foreach (var target in node.UpdateFor)
                {
                    if (string.IsNullOrEmpty(target)) continue;
                    if (!inRun.TryGetValue(target, out var baseItem)
                        && !inRun.TryGetValue(SplitNameAndVersion(target).name, out baseItem)) continue;
                    // A base item that requires its own update is installed after it.
                    if (RequiresItem(baseItem, node.Name)) continue;
                    Visit(baseItem.Name, baseItem);
                }
            }

            if (node != null && inRun.TryGetValue(name, out var runItem) && ReferenceEquals(runItem, node))
            {
                ordered.Add(node);
            }
        }

        bool RequiresItem(CatalogItem from, string wanted)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<CatalogItem>();
            pending.Push(from);
            while (pending.Count > 0)
            {
                foreach (var reqEntry in pending.Pop().Requires ?? new List<string>())
                {
                    var (reqName, _) = SplitNameAndVersion(reqEntry);
                    if (string.Equals(reqName, wanted, StringComparison.OrdinalIgnoreCase)) return true;
                    if (seen.Add(reqName) && catalog.TryGetValue(reqName.ToLowerInvariant(), out var next))
                        pending.Push(next);
                }
            }
            return false;
        }

        foreach (var item in runItems)
        {
            Visit(item.Name, item);
        }

        return ordered;
    }

    /// <summary>
    /// Returns the first entry of <paramref name="item"/>'s <c>requires</c> whose
    /// name is in <paramref name="failedItems"/>, or null when there is none.
    /// </summary>
    /// <param name="item">The catalog item about to be installed.</param>
    /// <param name="failedItems">Names of items that failed earlier in this run.</param>
    public static string? FindFailedRequirement(CatalogItem item, ICollection<string> failedItems)
    {
        if (item.Requires == null || failedItems.Count == 0)
        {
            return null;
        }

        foreach (var reqEntry in item.Requires)
        {
            var (reqName, _) = SplitNameAndVersion(reqEntry);
            if (failedItems.Contains(reqName, StringComparer.OrdinalIgnoreCase))
            {
                return reqEntry;
            }
        }

        return null;
    }

    /// <summary>
    /// The outcome for an item that is not attempted because one of its requirements
    /// failed earlier in the run, or null when none of them failed.
    /// </summary>
    public static Cimian.Core.Models.ItemOutcome? RequirementFailureOutcome(
        CatalogItem item, ICollection<string> failedItems, DateTime timestamp)
    {
        var requirement = FindFailedRequirement(item, failedItems);
        return requirement == null ? null : RequirementFailureOutcome(item, requirement, timestamp);
    }

    /// <summary>
    /// The outcome for an item that is not attempted because <paramref name="requirement"/>,
    /// one of its requires entries, failed to install.
    /// </summary>
    public static Cimian.Core.Models.ItemOutcome RequirementFailureOutcome(
        CatalogItem item, string requirement, DateTime timestamp)
        => new(item.Name, item.Version, "install", false,
            $"Required dependency failed to install: {requirement}", timestamp);

    private static Dictionary<string, List<string>> BuildUpdateForIndex(
        Dictionary<string, CatalogItem> catalog)
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in catalog)
        {
            var item = kvp.Value;
            if (item.UpdateFor == null || item.UpdateFor.Count == 0) continue;
            foreach (var target in item.UpdateFor)
            {
                if (string.IsNullOrEmpty(target)) continue;
                var key = target.ToLowerInvariant();
                if (!index.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    index[key] = list;
                }
                if (!list.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(item.Name);
                }
            }
        }
        return index;
    }

    /// <summary>
    /// Finds all items in the catalog that require the given item.
    /// This is used during removal to determine what dependent items also need to be removed.
    /// Migrated from Go: catalog.FindItemsRequiring() - catalog.go lines 292-320
    /// </summary>
    /// <param name="itemName">The item name to find dependents for</param>
    /// <param name="catalog">The loaded catalog dictionary</param>
    /// <returns>List of catalog items that require the given item</returns>
    public static List<CatalogItem> FindItemsRequiring(string itemName, Dictionary<string, CatalogItem> catalog)
    {
        var dependentItems = new List<CatalogItem>();

        foreach (var kvp in catalog)
        {
            var catalogItem = kvp.Value;
            if (catalogItem.Requires != null && catalogItem.Requires.Count > 0)
            {
                foreach (var reqItem in catalogItem.Requires)
                {
                    var (reqName, _) = SplitNameAndVersion(reqItem);

                    if (string.Equals(reqName, itemName, StringComparison.OrdinalIgnoreCase))
                    {
                        dependentItems.Add(catalogItem);
                        break; // No need to check more requires for this item
                    }
                }
            }
        }

        return dependentItems;
    }

    /// <summary>
    /// Whether a dependent is removed before the item it requires: it has to be installed, and
    /// not already on its way out, which is what stops items that require each other from looping.
    /// </summary>
    public static bool ShouldRemoveDependentFirst(string dependentName, List<string> installedItems, ISet<string> removing) =>
        !removing.Contains(dependentName) && IsItemInstalled(dependentName, installedItems);

    /// <summary>
    /// Splits an item name that may contain a version suffix.
    /// Handles formats like "itemname-1.0.0" or "itemname--1.0.0"
    /// Migrated from Go: catalog.SplitNameAndVersion() - catalog.go lines 393-424
    /// </summary>
    /// <param name="nameWithVersion">The combined name and version string</param>
    /// <returns>Tuple of (name, version) - version may be empty if not found</returns>
    public static (string name, string version) SplitNameAndVersion(string nameWithVersion)
    {
        if (string.IsNullOrEmpty(nameWithVersion))
        {
            return (string.Empty, string.Empty);
        }

        // Handle the double dash format first (itemname--version)
        if (nameWithVersion.Contains("--"))
        {
            var parts = nameWithVersion.Split(new[] { "--" }, 2, StringSplitOptions.None);
            if (parts.Length == 2)
            {
                return (parts[0], parts[1]);
            }
        }

        // Handle single dash format (itemname-version)
        // Need to be careful: some item names contain dashes
        // Look for the last dash followed by a digit (likely version)
        var lastDashIndex = nameWithVersion.LastIndexOf('-');
        if (lastDashIndex > 0 && lastDashIndex < nameWithVersion.Length - 1)
        {
            var afterDash = nameWithVersion[(lastDashIndex + 1)..];
            // Check if what follows looks like a version (starts with digit)
            if (char.IsDigit(afterDash[0]))
            {
                return (nameWithVersion[..lastDashIndex], afterDash);
            }
        }

        // No version found, return just the name
        return (nameWithVersion, string.Empty);
    }

    /// <summary>
    /// Checks if an item is installed by comparing against a list of installed items
    /// Migrated from Go: catalog.IsItemInstalled() - catalog.go lines 349-358
    /// </summary>
    public static bool IsItemInstalled(string itemName, List<string> installedItems)
    {
        var (checkName, _) = SplitNameAndVersion(itemName);

        foreach (var installed in installedItems)
        {
            var (installedName, _) = SplitNameAndVersion(installed);
            if (string.Equals(installedName, checkName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the version of an installed item, if available
    /// Migrated from Go: catalog.GetVersionFromInstalledItems() - catalog.go lines 375-389
    /// </summary>
    public static string GetVersionFromInstalledItems(string itemName, List<string> installedItems)
    {
        var (checkName, _) = SplitNameAndVersion(itemName);

        foreach (var installed in installedItems)
        {
            var (installedName, installedVersion) = SplitNameAndVersion(installed);
            if (string.Equals(installedName, checkName, StringComparison.OrdinalIgnoreCase))
            {
                return installedVersion;
            }
        }

        return string.Empty;
    }

    #endregion
}

/// <summary>A local catalog exists but cannot be read right now; the run stops and retries later.</summary>
public sealed class CatalogUnavailableException(string message) : Exception(message);
