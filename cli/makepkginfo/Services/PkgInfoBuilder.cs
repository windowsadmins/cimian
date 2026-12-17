using Cimian.CLI.Makepkginfo.Models;
using Cimian.Core;
using Cimian.Core.Services;

namespace Cimian.CLI.Makepkginfo.Services;

/// <summary>
/// Service for creating and managing pkgsinfo files
/// Migrated from Go: cmd/makepkginfo/main.go
/// </summary>
public class PkgInfoBuilder
{
    private readonly MetadataExtractor _extractor;

    public PkgInfoBuilder()
    {
        _extractor = new MetadataExtractor();
    }

    public PkgInfoBuilder(MetadataExtractor extractor)
    {
        _extractor = extractor;
    }

    /// <summary>
    /// Configuration for loading repository settings
    /// </summary>
    public static readonly string DefaultConfigPath = CimianPaths.ConfigYaml;

    /// <summary>
    /// Loads Cimian configuration from the config file
    /// </summary>
    public CimianConfig LoadConfig(string configPath)
    {
        string yaml;
        try
        {
            yaml = File.ReadAllText(configPath);
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException(Cimian.Core.Services.ManagedInstallsSecurity.ConfigNeedsElevation);
        }
        var config = YamlUtils.Deserializer.Deserialize<CimianConfig>(yaml) ?? new CimianConfig();
        config.RepoPath = RepoPathConfig.Read(yaml);
        return config;
    }

    /// <summary>
    /// Creates a new minimal pkgsinfo stub file
    /// </summary>
    public void CreateNewPkgsInfo(string pkgsinfoPath, string name)
    {
        var pkgsinfo = new PkgsInfo
        {
            Name = name,
            Version = DateTime.Now.ToString("yyyy.MM.dd"),
            Catalogs = new List<string> { "Testing" },
            UnattendedInstall = true
        };

        var yaml = SerializePkgsInfo(pkgsinfo);
        
        // Ensure directory exists
        var dir = Path.GetDirectoryName(pkgsinfoPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(pkgsinfoPath, yaml);
    }

    /// <summary>
    /// Builds the InstallItem that represents MSI install identity in the pkgsinfo.
    /// Internal so unit tests can verify the mapping from MsiMetadata without
    /// needing a real MSI on disk.
    ///
    /// Munki convention: MSI install identity belongs in installs[] of type=msi,
    /// not as a hash-only file entry pointing at the .msi artifact itself. The
    /// ProductCode/UpgradeCode are what managedsoftwareupdate uses to verify
    /// Windows Installer registration. Empty extractor results pass through as
    /// null so OmitNull suppresses the keys.
    ///
    /// Version is populated from the MSI's ProductVersion (the truncated form
    /// that lands in the uninstall registry, e.g. 26.5.612 for cimipkg-built
    /// date-format catalogs). StatusService's installs[] check compares against
    /// DisplayVersion, so omitting installs[].version makes it fall back to the
    /// top-level catalog version — which for date-format builds (YYYY.MM.DD.HHMM)
    /// will never match the registry's truncated form and loops on every cycle.
    /// </summary>
    public static InstallItem BuildMsiInstallItem(MetadataExtractor.MsiMetadata meta) =>
        new()
        {
            Type = "msi",
            ProductCode = string.IsNullOrEmpty(meta.ProductCode) ? null : meta.ProductCode,
            UpgradeCode = string.IsNullOrEmpty(meta.UpgradeCode) ? null : meta.UpgradeCode,
            Version = string.IsNullOrEmpty(meta.ProductVersion) ? null : meta.ProductVersion
        };

    /// <summary>
    /// Gathers installer information and builds a PkgsInfo object
    /// </summary>
    public PkgsInfo BuildFromInstaller(string installerPath, PkgsInfoOptions options)
    {
        var extension = Path.GetExtension(installerPath).ToLowerInvariant();
        
        string metaName = ParsePackageName(Path.GetFileName(installerPath));
        string metaVersion = "";
        string metaDeveloper = "";
        string metaDesc = "";
        string installerType = "unknown";
        string productCode = "";
        string upgradeCode = "";
        string? metaIdent = null;
        var installs = new List<InstallItem>();

        switch (extension)
        {
            case ".msi":
                installerType = "msi";
                var msiMeta = _extractor.ExtractMsiMetadata(installerPath);
                metaName = msiMeta.ProductName;
                metaVersion = msiMeta.ProductVersion;
                metaDeveloper = msiMeta.Developer;
                metaDesc = msiMeta.Description;
                productCode = msiMeta.ProductCode;
                upgradeCode = msiMeta.UpgradeCode;

                // Installer-type wrappers (ARPSYSTEMCOMPONENT=1) carry a hidden per-build
                // ProductCode that detects the WRAPPER, not the wrapped app — never emit it.
                // Wrapped-app detection is authored in the repo (pre-commit enforces it).
                if (!msiMeta.IsInstallerType)
                    installs.Add(BuildMsiInstallItem(msiMeta));
                break;

            case ".exe":
                installerType = "exe";
                metaVersion = _extractor.ExtractExeVersion(installerPath) ?? "";
                
                installs.Add(new InstallItem
                {
                    Type = "file",
                    Path = installerPath,
                    Md5Checksum = _extractor.CalculateMd5(installerPath),
                    Version = metaVersion
                });
                break;

            case ".nupkg":
                installerType = "nupkg";
                var nupkgMeta = _extractor.ExtractNupkgMetadata(installerPath);
                metaIdent = nupkgMeta.Identifier;
                metaName = nupkgMeta.Name;
                metaVersion = nupkgMeta.Version;
                metaDeveloper = nupkgMeta.Developer;
                metaDesc = nupkgMeta.Description;
                
                installs.Add(new InstallItem
                {
                    Type = "file",
                    Path = installerPath,
                    Md5Checksum = _extractor.CalculateMd5(installerPath),
                    Version = metaVersion
                });
                break;

            default:
                installs.Add(new InstallItem
                {
                    Type = "file",
                    Path = installerPath,
                    Md5Checksum = _extractor.CalculateMd5(installerPath)
                });
                break;
        }

        // Apply option overrides
        var finalName = !string.IsNullOrEmpty(options.Name) ? options.Name : metaName;
        var finalVersion = !string.IsNullOrEmpty(options.Version) ? options.Version : metaVersion;
        if (string.IsNullOrEmpty(finalVersion))
        {
            finalVersion = DateTime.Now.ToString("yyyy.MM.dd");
        }
        var finalDeveloper = !string.IsNullOrEmpty(options.Developer) ? options.Developer : metaDeveloper;
        var finalDesc = !string.IsNullOrEmpty(options.Description) ? options.Description : metaDesc;

        var pkgsinfo = new PkgsInfo
        {
            Name = finalName,
            DisplayName = options.DisplayName,
            Identifier = metaIdent,
            Version = finalVersion,
            Catalogs = options.Catalogs ?? new List<string> { "Development" },
            Category = options.Category,
            Developer = finalDeveloper,
            Description = finalDesc,
            InstallerType = installerType,
            UnattendedInstall = options.UnattendedInstall,
            UnattendedUninstall = options.UnattendedUninstall,
            OnDemand = options.OnDemand,
            MinOSVersion = options.MinOSVersion,
            MaxOSVersion = options.MaxOSVersion,
            MinCimianVersion = options.MinCimianVersion,
            UnusedSoftwareRemovalInfo = BuildUnusedRemovalInfo(options),
            Installs = installs
        };

        // Build installer info
        try
        {
            var sizeKB = _extractor.GetFileSizeKB(installerPath);
            var hash = _extractor.CalculateSha256(installerPath);

            pkgsinfo.Installer = new Installer
            {
                Location = NormalizeWindowsPath(Path.GetFileName(installerPath)),
                Hash = hash,
                Type = installerType,
                Size = sizeKB
            };
            // ProductCode/UpgradeCode intentionally left off the installer block —
            // they're carried in the installs[] type=msi entry above.
        }
        catch
        {
            // Ignore file info errors
        }

        // Load scripts if specified
        if (!string.IsNullOrEmpty(options.InstallCheckScriptPath))
        {
            pkgsinfo.InstallCheckScript = ReadFileOrEmpty(options.InstallCheckScriptPath);
        }
        if (!string.IsNullOrEmpty(options.UninstallCheckScriptPath))
        {
            pkgsinfo.UninstallCheckScript = ReadFileOrEmpty(options.UninstallCheckScriptPath);
        }
        if (!string.IsNullOrEmpty(options.PreinstallScriptPath))
        {
            pkgsinfo.PreinstallScript = ReadFileOrEmpty(options.PreinstallScriptPath);
        }
        if (!string.IsNullOrEmpty(options.PostinstallScriptPath))
        {
            pkgsinfo.PostinstallScript = ReadFileOrEmpty(options.PostinstallScriptPath);
        }
        if (!string.IsNullOrEmpty(options.PreuninstallScriptPath))
        {
            pkgsinfo.PreuninstallScript = ReadFileOrEmpty(options.PreuninstallScriptPath);
        }
        if (!string.IsNullOrEmpty(options.PostuninstallScriptPath))
        {
            pkgsinfo.PostuninstallScript = ReadFileOrEmpty(options.PostuninstallScriptPath);
        }
        if (!string.IsNullOrEmpty(options.UninstallerPath))
        {
            // Emit the canonical one-element `uninstaller:` sequence. Only
            // Uninstaller[0] is ever consumed (InstallerService.UninstallAsync), so a
            // single entry is the complete shape. Type is inferred from the extension
            // and drives the removal dispatch on the client; an unrecognised
            // extension is left null, which UninstallAsync treats as msi.
            pkgsinfo.Uninstaller =
            [
                new Installer
                {
                    Type = InferUninstallerType(options.UninstallerPath),
                    Location = options.UninstallerPath
                }
            ];
        }

        // Process additional -f file paths
        if (options.AdditionalFiles?.Count > 0)
        {
            var userInstalls = BuildInstallsArray(options.AdditionalFiles);
            
            bool hasValidVersion = !string.IsNullOrEmpty(pkgsinfo.Version) && pkgsinfo.Version != "1.0.0";
            
            foreach (var install in userInstalls)
            {
                var fileVersion = install.Version;
                install.Version = null; // Remove per-file version from final YAML
                
                if (!hasValidVersion && !string.IsNullOrEmpty(fileVersion) && fileVersion != "1.0.0")
                {
                    pkgsinfo.Version = fileVersion;
                    hasValidVersion = true;
                }
            }
            
            pkgsinfo.Installs ??= new List<InstallItem>();
            pkgsinfo.Installs.AddRange(userInstalls);
        }

        return pkgsinfo;
    }

    /// <summary>
    /// Builds an installs array from file paths (for -f option)
    /// </summary>
    public List<InstallItem> BuildInstallsArray(List<string> filePaths)
    {
        var items = new List<InstallItem>();

        foreach (var path in filePaths)
        {
            var absPath = Path.GetFullPath(path);
            
            if (!File.Exists(absPath) || (File.GetAttributes(absPath) & FileAttributes.Directory) != 0)
            {
                Console.Error.WriteLine($"Skipping -f path: '{path}'");
                continue;
            }

            try
            {
                var md5 = _extractor.CalculateMd5(absPath);
                string? fileVersion = null;

                if (OperatingSystem.IsWindows() && 
                    Path.GetExtension(absPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    fileVersion = _extractor.ExtractExeVersion(absPath);
                }

                var finalPath = ReplacePathUserProfile(absPath);

                items.Add(new InstallItem
                {
                    Type = "file",
                    Path = finalPath,
                    Md5Checksum = md5,
                    Version = fileVersion
                });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error processing {path}: {ex.Message}");
            }
        }

        return items;
    }

    /// <summary>
    /// Serializes a PkgsInfo object to YAML via the canonical Cimian pkginfo
    /// writer (priority key order, OmitNull, literal multiline). The model's
    /// per-field [YamlMember(Order=N)] attributes are ignored — YamlUtils
    /// imposes the cross-tool canonical ordering instead.
    /// </summary>
    public string SerializePkgsInfo(PkgsInfo pkgsinfo)
        => YamlUtils.SerializePkgInfo(pkgsinfo);

    /// <summary>
    /// Parses the package name from a filename (removes extension)
    /// </summary>
    private static string ParsePackageName(string filename)
    {
        return Path.GetFileNameWithoutExtension(filename);
    }

    /// <summary>
    /// Normalizes Windows paths (forward slashes)
    /// </summary>
    private static string NormalizeWindowsPath(string path)
    {
        return path.Replace('\\', '/');
    }

    /// <summary>
    /// Replaces user profile path with placeholder
    /// </summary>
    private static string ReplacePathUserProfile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrEmpty(userProfile))
        {
            return path;
        }

        if (path.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
        {
            return "%USERPROFILE%" + path[userProfile.Length..];
        }

        return path;
    }

    /// <summary>
    /// Reads a file or returns empty string
    /// </summary>

    /// <summary>
    /// Picks the uninstaller `type` from the file extension so the client dispatches
    /// removal correctly (msi -> msiexec /x, exe -> process, ps1 -> script host).
    /// Returns null for anything unrecognised rather than guessing, which leaves
    /// UninstallAsync on its existing default path.
    /// </summary>
    internal static string? InferUninstallerType(string uninstallerPath)
    {
        var ext = System.IO.Path.GetExtension(uninstallerPath ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".msi" => "msi",
            ".exe" => "exe",
            ".ps1" => "ps1",
            _ => null
        };
    }
    private static string? ReadFileOrEmpty(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Assembles unused_software_removal_info from the flat CLI options;
    /// null (key omitted) when none of them were supplied.
    /// </summary>
    private static UnusedSoftwareRemovalInfo? BuildUnusedRemovalInfo(PkgsInfoOptions options)
    {
        if (options.UnusedRemovalDays is null
            && (options.UnusedPaths is null || options.UnusedPaths.Count == 0)
            && options.UnusedMinimumHistoryDays is null)
        {
            return null;
        }

        return new UnusedSoftwareRemovalInfo
        {
            RemovalDays = options.UnusedRemovalDays,
            Paths = options.UnusedPaths,
            MinimumHistoryDays = options.UnusedMinimumHistoryDays,
        };
    }
}

/// <summary>
/// Options for building a PkgsInfo
/// </summary>
public class PkgsInfoOptions
{
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? Version { get; set; }
    public List<string>? Catalogs { get; set; }
    public string? Category { get; set; }
    public string? Developer { get; set; }
    public string? Description { get; set; }
    public bool UnattendedInstall { get; set; }
    public bool UnattendedUninstall { get; set; }
    public bool OnDemand { get; set; }
    public int? UnusedRemovalDays { get; set; }
    public List<string>? UnusedPaths { get; set; }
    public int? UnusedMinimumHistoryDays { get; set; }
    public string? MinOSVersion { get; set; }
    public string? MaxOSVersion { get; set; }
    public string? MinCimianVersion { get; set; }
    public string? InstallCheckScriptPath { get; set; }
    public string? UninstallCheckScriptPath { get; set; }
    public string? PreinstallScriptPath { get; set; }
    public string? PostinstallScriptPath { get; set; }
    public string? PreuninstallScriptPath { get; set; }
    public string? PostuninstallScriptPath { get; set; }
    /// <summary>Path to the uninstaller; emitted as `uninstaller: [ ... ]`.</summary>
    public string? UninstallerPath { get; set; }
    public List<string>? AdditionalFiles { get; set; }
}
