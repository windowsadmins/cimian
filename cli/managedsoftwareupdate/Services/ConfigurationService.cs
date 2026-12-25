using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.Core;
using Cimian.Core.Services;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// Service for loading and managing Cimian configuration
/// Migrated from Go pkg/config
/// </summary>
public class ConfigurationService
{
    private readonly IDeserializer _deserializer;
    private readonly ISerializer _serializer;
    private readonly Func<IReadOnlyDictionary<string, object>?> _readPolicy;
    private readonly Func<IReadOnlyDictionary<string, object>?> _readMachineSettings;

    private static readonly Func<IReadOnlyDictionary<string, object>?> NoValues = () => null;

    public ConfigurationService() : this(SettingsLayers.PolicyRegistryPath)
    {
    }

    /// <summary>
    /// Reads policy from <paramref name="policyRegistryPath"/> under HKLM, and the machine
    /// settings key, or skips both when it is null, so tests do not pick up this computer's.
    /// </summary>
    internal ConfigurationService(string? policyRegistryPath)
        : this(
            policyRegistryPath is null ? NoValues : () => SettingsLayers.ReadMachineKey(policyRegistryPath),
            policyRegistryPath is null ? NoValues : () => SettingsLayers.ReadMachineKey(SettingsLayers.MachineSettingsRegistryPath))
    {
    }

    /// <summary>
    /// Takes the policy and machine settings layers as readers, so tests can supply them
    /// without writing HKLM.
    /// </summary>
    internal ConfigurationService(
        Func<IReadOnlyDictionary<string, object>?> readPolicy,
        Func<IReadOnlyDictionary<string, object>?> readMachineSettings)
    {
        _readPolicy = readPolicy;
        _readMachineSettings = readMachineSettings;
        _deserializer = new DeserializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .WithTypeConverter(new HeaderListConverter())
            .IgnoreUnmatchedProperties()
            .Build();

        _serializer = new SerializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .WithTypeConverter(new HeaderListConverter())
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build();
    }

    /// <summary>
    /// Where each setting set by a registry layer in the last load came from:
    /// <see cref="SettingsLayers.PolicySource"/> or <see cref="SettingsLayers.MachineSettingsSource"/>.
    /// A setting that is absent took its value from Config.yaml or the default.
    /// </summary>
    public IReadOnlyDictionary<string, string> LastLoadSources { get; private set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Loads configuration from the default path
    /// </summary>
    public CimianConfig LoadConfig()
    {
        return LoadConfig(CimianConfig.ConfigPath);
    }

    /// <summary>
    /// Applies the machine settings key and then policy over <paramref name="config"/>, so
    /// policy wins. Fleet-wide settings can ship as an MDM configuration profile instead
    /// of per-device file edits.
    /// </summary>
    private CimianConfig ApplyRegistryLayers(CimianConfig config)
    {
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, read) in new[]
                 {
                     (SettingsLayers.MachineSettingsSource, _readMachineSettings),
                     (SettingsLayers.PolicySource, _readPolicy)
                 })
        {
            var applied = SettingsLayers.Apply(config, read(), source, ValidateSetting, ConsoleLogger.Warn);
            foreach (var name in applied)
            {
                sources[name] = source;
            }
        }
        LastLoadSources = sources;
        return config;
    }

    /// <summary>
    /// Applies -v/-vvv for this run. A command-line flag outranks every other source, so
    /// this runs after <see cref="LoadConfig(string)"/> and again after any reload.
    /// </summary>
    public static void ApplyCommandLineVerbosity(CimianConfig config, int verbosity)
    {
        if (verbosity >= 1)
        {
            config.Verbose = true;
            config.LogLevel = "INFO";
        }

        if (verbosity >= 3)
        {
            config.Debug = true;
            config.LogLevel = "DEBUG";
        }
    }

    /// <summary>
    /// Range checks for values from the registry layers; a rejected value leaves the
    /// lower layer's value in place.
    /// </summary>
    internal static string? ValidateSetting(string name, object value) => (name, value) switch
    {
        (nameof(CimianConfig.InstallerTimeout), int seconds) when seconds < 60 => "must be at least 60 seconds",
        (_, int number) when number < 0 => "must not be negative",
        _ => null
    };

    /// <summary>
    /// Loads configuration from a specific path. Precedence, highest first: policy
    /// (HKLM\SOFTWARE\Policies\Cimian, delivered by MDM or Group Policy), machine settings
    /// (HKLM\SOFTWARE\Cimian\Settings), the file at <paramref name="path"/>, then the
    /// defaults. Command-line flags are applied over the result by the caller.
    /// </summary>
    public CimianConfig LoadConfig(string path) =>
        LoadConfig(path, requireTrusted: ManagedInstallsSecurity.IsUnder(path, CimianPaths.ManagedInstallsRoot));

    /// <summary>
    /// Loads the ManagedInstalls configuration or stops the run. It never falls back to
    /// defaults: without policy they point at an example repository, and a user who
    /// could make the load fail (by holding the file open, say) could otherwise steer
    /// every run there.
    /// </summary>
    private CimianConfig LoadTrustedConfig(string path)
    {
        // Read first, so "held open" and "untrusted" are reported as what they are.
        string yaml;
        try
        {
            yaml = File.ReadAllText(path);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigurationRefusedException(ManagedInstallsSecurity.ConfigNeedsElevation);
        }
        catch (IOException ex)
        {
            throw new ConfigurationRefusedException($"Could not read configuration {path}: {ex.Message}");
        }

        if (!ManagedInstallsSecurity.IsSafeToExecute(path, out var reason))
        {
            throw new ConfigurationRefusedException($"Refusing configuration {path}: {reason}");
        }

        try
        {
            var config = _deserializer.Deserialize<CimianConfig>(yaml);
            return RequireKnownRepoFormat(
                ConstrainCachePath(ApplyRegistryLayers(NormalizePaths(config ?? GetDefaultConfig()))), path);
        }
        catch (ConfigurationRefusedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ConfigurationRefusedException($"Configuration {path} could not be parsed: {ex.Message}");
        }
    }

    /// <summary>
    /// The ManagedInstalls Config.yaml is missing: never written, or moved to quarantine
    /// by the permissions repair because someone other than an administrator owned it. The
    /// run goes on only when policy or machine settings name the repository; the built-in
    /// defaults point at an example repository and are never used in its place.
    /// </summary>
    private CimianConfig LoadWithoutTrustedConfig(string path)
    {
        var config = ApplyRegistryLayers(GetDefaultConfig());
        if (LastLoadSources.ContainsKey(nameof(CimianConfig.SoftwareRepoURL)))
        {
            ConsoleLogger.Warn($"{path} is missing; running on the settings policy and machine settings supply");
            return RequireKnownRepoFormat(ConstrainCachePath(config), path);
        }

        throw new ConfigurationRefusedException(
            $"{path} is missing, and neither MDM policy nor machine settings set SoftwareRepoURL. Not running on the built-in defaults. " +
            $"If the permissions repair moved it, it is in {CimianPaths.QuarantineDir}; restore it with SYSTEM or Administrators as its owner.");
    }

    /// <summary>
    /// SYSTEM installs what it downloads into CachePath, so it is checked here and nowhere
    /// changed. Inside ManagedInstalls only Cache\ or a folder in it is a cache. Outside, a
    /// folder is used only when it already exists, is not a system or shared folder, and is
    /// protected and closed to everyone but SYSTEM and Administrators up to the volume root.
    /// Anything else falls back to Cache\ with a warning.
    /// </summary>
    internal static CimianConfig ConstrainCachePath(CimianConfig config)
    {
        var cachePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.CachePath));
        var isDefault = string.Equals(cachePath, CimianPaths.CacheDir, StringComparison.OrdinalIgnoreCase);
        if (isDefault || ManagedInstallsSecurity.IsUnder(cachePath, CimianPaths.CacheDir))
        {
            return config;
        }

        string? reason;
        if (string.Equals(cachePath, CimianPaths.ManagedInstallsRoot, StringComparison.OrdinalIgnoreCase)
            || ManagedInstallsSecurity.IsUnder(cachePath, CimianPaths.ManagedInstallsRoot))
        {
            reason = "inside ManagedInstalls only Cache\\ is a cache";
        }
        else
        {
            ManagedInstallsSecurity.IsUsableExternalCache(cachePath, out reason);
        }

        if (reason != null)
        {
            ConsoleLogger.Warn($"Not using CachePath {config.CachePath}: {reason}. Using {CimianPaths.CacheDir} instead.");
            config.CachePath = CimianPaths.CacheDir;
        }
        return config;
    }

    /// <summary>
    /// A RepoFormat other than yaml or plist stops the run: the client would ask for every
    /// catalog and manifest in the wrong form, and a warning alone is easy to miss.
    /// </summary>
    internal static CimianConfig RequireKnownRepoFormat(CimianConfig config, string path)
    {
        try
        {
            RepoFormatParser.Parse(config.RepoFormat);
        }
        catch (ArgumentException ex)
        {
            throw new ConfigurationRefusedException($"Configuration {path}: {ex.Message}");
        }
        return config;
    }

    internal CimianConfig LoadConfig(string path, bool requireTrusted)
    {
        if (!File.Exists(path))
        {
            return requireTrusted ? LoadWithoutTrustedConfig(path) : ApplyRegistryLayers(GetDefaultConfig());
        }

        if (requireTrusted)
        {
            return LoadTrustedConfig(path);
        }

        CimianConfig config;
        try
        {
            var yaml = File.ReadAllText(path);
            config = _deserializer.Deserialize<CimianConfig>(yaml);
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Failed to load configuration from {path}: {ex.Message}");
            return ApplyRegistryLayers(GetDefaultConfig());
        }

        return RequireKnownRepoFormat(
            ApplyRegistryLayers(NormalizePaths(config ?? GetDefaultConfig())), path);
    }

    /// <summary>
    /// An explicit empty string in Config.yaml (older bootstraps wrote
    /// CachePath: "") deserialises over the CimianPaths default, and every
    /// Path.Combine on it then yields a relative path resolved against the
    /// process working directory - Program Files\Cimian when launched by the
    /// watcher service. Downloads landed there, outside the retention sweep,
    /// and filled system drives. Blank means "default", never "here".
    /// </summary>
    private static CimianConfig NormalizePaths(CimianConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.CachePath))
        {
            config.CachePath = CimianPaths.CacheDir;
        }
        if (string.IsNullOrWhiteSpace(config.CatalogsPath))
        {
            config.CatalogsPath = CimianPaths.CatalogsDir;
        }
        if (string.IsNullOrWhiteSpace(config.ManifestsPath))
        {
            config.ManifestsPath = CimianPaths.ManifestsDir;
        }
        return config;
    }

    /// <summary>
    /// Saves configuration to the default path
    /// </summary>
    public void SaveConfig(CimianConfig config)
    {
        SaveConfig(config, CimianConfig.ConfigPath);
    }

    /// <summary>
    /// Saves configuration to a specific path
    /// </summary>
    public void SaveConfig(CimianConfig config, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var yaml = _serializer.Serialize(config);
        File.WriteAllText(path, yaml);
    }

    /// <summary>
    /// Returns default configuration
    /// </summary>
    public CimianConfig GetDefaultConfig()
    {
        return new CimianConfig
        {
            SoftwareRepoURL = "https://your-repo.example.com",
            ClientIdentifier = Environment.MachineName,
            CachePath = CimianPaths.CacheDir,
            CatalogsPath = CimianPaths.CatalogsDir,
            ManifestsPath = CimianPaths.ManifestsDir,
            LogLevel = "INFO",
            InstallerTimeout = 900,
            Catalogs = new List<string> { "Production" }
        };
    }

    /// <summary>
    /// Validates the configuration
    /// </summary>
    public List<string> ValidateConfig(CimianConfig config)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(config.SoftwareRepoURL))
        {
            errors.Add("SoftwareRepoURL is required");
        }
        else if (FileRepoHandler.LocalFolder(config.SoftwareRepoURL) == null &&
                 (!Uri.TryCreate(config.SoftwareRepoURL, UriKind.Absolute, out var uri) ||
                  (uri.Scheme != "http" && uri.Scheme != "https")))
        {
            errors.Add("SoftwareRepoURL must be an HTTP or HTTPS URL, or a file:// folder on this computer for testing");
        }

        if (string.IsNullOrWhiteSpace(config.CachePath))
        {
            errors.Add("CachePath is required");
        }

        if (config.InstallerTimeout < 60)
        {
            errors.Add("InstallerTimeout must be at least 60 seconds");
        }

        return errors;
    }

    /// <summary>
    /// Ensures all required directories exist
    /// </summary>
    public void EnsureDirectoriesExist(CimianConfig config)
    {
        // Before creating anything: a device provisioned before the lowercase convention
        // still has ManagedInstalls\Logs, and every path built from CimianPaths resolves
        // onto it because NTFS is case-insensitive. Renaming it here means the reported
        // path matches the convention from the next session on. Best effort by design.
        foreach (var conventionDir in CimianPaths.ConventionDirs)
        {
            CimianPaths.NormalizeDirectoryCasing(conventionDir);
        }

        var directories = new[]
        {
            config.CachePath,
            config.CatalogsPath,
            config.ManifestsPath,
            CimianPaths.LogsDir,
            CimianPaths.ReportsDir
        };

        foreach (var dir in directories)
        {
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }
}

/// <summary>
/// The ManagedInstalls configuration could not be used. The run stops rather than carry on
/// with defaults.
/// </summary>
public sealed class ConfigurationRefusedException(string message) : Exception(message);
