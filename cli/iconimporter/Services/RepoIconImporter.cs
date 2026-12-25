using System.Runtime.Versioning;
using Cimian.CLI.Cimiimport.Services;
using Cimian.CLI.Makecatalogs.Models;
using Cimian.CLI.Makecatalogs.Services;
using Cimian.Core.Version;

namespace Cimian.CLI.Iconimporter.Services;

/// <summary>How a run went, by item name.</summary>
internal sealed class IconImportResult
{
    public List<string> Written { get; } = new();
    public List<string> Existing { get; } = new();
    public List<string> NoIcon { get; } = new();
    public List<string> Failed { get; } = new();
    public List<string> Unknown { get; } = new();
}

/// <summary>
/// Writes <c>icons/&lt;icon_name or name&gt;.png</c> for the newest version of each item in a
/// repository, which is the file the client fetches and Managed Software Center shows.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RepoIconImporter
{
    private readonly IconExtractor _extractor = new();
    private readonly Action<string> _log;

    public RepoIconImporter(Action<string>? log = null) => _log = log ?? Console.WriteLine;

    public IconImportResult Run(string repoPath, IReadOnlyCollection<string> itemNames, bool force)
    {
        var builder = new CatalogBuilder(log: _ => { }, warn: m => _log($"WARNING: {m}"), success: _ => { });
        var wanted = new HashSet<string>(itemNames, StringComparer.OrdinalIgnoreCase);
        var groups = builder.ScanRepo(repoPath)
            .Where(p => !string.IsNullOrWhiteSpace(p.Name) && (wanted.Count == 0 || wanted.Contains(p.Name)))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new IconImportResult();
        result.Unknown.AddRange(wanted.Where(w => !groups.Any(g => g.Key.Equals(w, StringComparison.OrdinalIgnoreCase))));
        foreach (var name in result.Unknown)
            _log($"WARNING: No pkgsinfo named {name}");

        // Items can share one icon_name; it is written once per run.
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            _log($"Processing {group.Key}...");
            var newest = Newest(group.ToList());

            var iconFile = IconFileName(newest[0]);
            if (iconFile == null)
            {
                _log($"  Not a usable icon file name: {newest[0].IconName ?? newest[0].Name}");
                result.Failed.Add(group.Key);
                continue;
            }

            var iconPath = Path.Combine(repoPath, "icons", iconFile);
            if (done.Contains(iconFile) || (!force && File.Exists(iconPath)))
            {
                _log($"  Found existing icon at icons/{iconFile}");
                result.Existing.Add(group.Key);
                continue;
            }

            var (png, failed) = Extract(repoPath, newest);
            if (png != null)
            {
                try
                {
                    Write(iconPath, png);
                    done.Add(iconFile);
                    _log($"  Wrote: icons/{iconFile}");
                    result.Written.Add(group.Key);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log($"  Could not write icons/{iconFile}: {ex.Message}");
                    result.Failed.Add(group.Key);
                }
            }
            else
            {
                (failed ? result.Failed : result.NoIcon).Add(group.Key);
            }
        }

        return result;
    }

    // Every pkgsinfo of the newest version: one per architecture.
    private static List<PkgsInfo> Newest(List<PkgsInfo> items)
    {
        var newest = items[0].Version;
        foreach (var item in items)
        {
            if (VersionService.CompareVersions(item.Version, newest) > 0)
                newest = item.Version;
        }
        return items
            .Where(i => VersionService.CompareVersions(i.Version, newest) == 0)
            .OrderBy(i => i.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The file the client asks for: icon_name, or "&lt;name&gt;.png". Null when it is not a
    /// plain file name, since the icons folder is flat.
    /// </summary>
    internal static string? IconFileName(PkgsInfo item)
    {
        var fileName = string.IsNullOrWhiteSpace(item.IconName) ? item.Name.Trim() + ".png" : item.IconName.Trim();
        if (fileName.Contains("..") || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;
        return Path.HasExtension(fileName) ? fileName : fileName + ".png";
    }

    /// <summary>The installer's path under pkgs/, or null when it is elsewhere.</summary>
    internal static string? InstallerPath(string repoPath, string location)
    {
        if (location.Contains("://"))
            return null;

        var pkgs = Path.GetFullPath(Path.Combine(repoPath, "pkgs")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(pkgs, location.TrimStart('/', '\\')));
        return full.StartsWith(pkgs, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private (byte[]? Png, bool Failed) Extract(string repoPath, List<PkgsInfo> items)
    {
        var failed = false;
        foreach (var item in items)
        {
            var location = item.Installer?.Location;
            if (string.IsNullOrWhiteSpace(location))
            {
                _log("  No installer in the pkgsinfo");
                continue;
            }

            var path = InstallerPath(repoPath, location);
            if (path == null)
            {
                _log($"  Installer is not under pkgs/: {location}");
                continue;
            }
            if (!IconExtractor.IsSupported(path))
            {
                _log($"  Can't process installer type: {Path.GetExtension(path)}");
                continue;
            }
            if (!File.Exists(path))
            {
                _log($"  Installer not found: {location}");
                failed = true;
                continue;
            }

            try
            {
                if (_extractor.ExtractPng(path) is { } png)
                    return (png, false);
                _log("  No application icons found.");
            }
            catch (Exception ex)
            {
                _log($"  Could not read {location}: {ex.Message}");
                failed = true;
            }
        }
        return (null, failed);
    }

    // Written beside the target and moved over it, so a failed run leaves no half icon.
    private static void Write(string iconPath, byte[] png)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
        var temp = iconPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, png);
            File.Move(temp, iconPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
