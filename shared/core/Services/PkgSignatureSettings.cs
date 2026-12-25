using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cimian.Core.Services;

/// <summary>
/// PkgRequireSignature and PkgAllowedSigners, for the code that installs a .pkg without the
/// rest of the client's configuration. Precedence is the client's: policy, then machine
/// settings, then Config.yaml.
/// </summary>
public sealed class PkgSignatureSettings
{
    [YamlMember(Alias = "PkgRequireSignature")]
    public bool PkgRequireSignature { get; set; }

    /// <summary>Never null: a blank key in Config.yaml means no signer.</summary>
    [YamlMember(Alias = "PkgAllowedSigners")]
    public List<string> PkgAllowedSigners
    {
        get => _allowedSigners;
        set => _allowedSigners = value ?? new();
    }

    private List<string> _allowedSigners = new();

    /// <summary>Reads the settings of this computer.</summary>
    public static PkgSignatureSettings Load() => Load(
        CimianPaths.ConfigYaml,
        path => ManagedInstallsSecurity.IsSafeToExecute(path, out var reason) ? null : reason,
        SettingsLayers.ReadMachineKey(SettingsLayers.MachineSettingsRegistryPath),
        SettingsLayers.ReadMachineKey(SettingsLayers.PolicyRegistryPath));

    /// <summary>
    /// Without a Config.yaml a signature is required and no signer accepted, except for what
    /// policy or machine settings supply: the client does not run on built-in defaults
    /// either. A file that cannot be read, parsed or trusted refuses every package.
    /// </summary>
    internal static PkgSignatureSettings Load(
        string path,
        Func<string, string?> untrusted,
        IReadOnlyDictionary<string, object>? machineSettings,
        IReadOnlyDictionary<string, object>? policy)
    {
        var settings = new PkgSignatureSettings { PkgRequireSignature = true };
        var refused = false;
        try
        {
            if (File.Exists(path))
            {
                if (untrusted(path) is { } reason)
                {
                    throw new InvalidOperationException(reason);
                }
                settings = Parse(File.ReadAllText(path));
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Cannot use {path} for the package signature settings: {ex.Message}");
            refused = true;
        }

        SettingsLayers.Apply(settings, machineSettings, SettingsLayers.MachineSettingsSource, warn: ConsoleLogger.Warn);
        SettingsLayers.Apply(settings, policy, SettingsLayers.PolicySource, warn: ConsoleLogger.Warn);

        if (refused)
        {
            settings.PkgRequireSignature = true;
            settings.PkgAllowedSigners = new();
        }
        return settings;
    }

    internal static PkgSignatureSettings Parse(string yaml) =>
        new DeserializerBuilder()
            .WithNamingConvention(PascalCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<PkgSignatureSettings>(yaml) ?? new PkgSignatureSettings();
}
