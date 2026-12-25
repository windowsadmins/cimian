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

    [YamlMember(Alias = "PkgAllowedSigners")]
    public List<string> PkgAllowedSigners { get; set; } = new();

    /// <summary>
    /// Reads the settings of this computer. A Config.yaml that exists but cannot be read,
    /// parsed or trusted requires a signature and accepts no signer.
    /// </summary>
    public static PkgSignatureSettings Load()
    {
        var path = CimianPaths.ConfigYaml;
        var settings = new PkgSignatureSettings();
        var refused = false;
        try
        {
            if (File.Exists(path))
            {
                if (!ManagedInstallsSecurity.IsSafeToExecute(path, out var reason))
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

        SettingsLayers.Apply(settings, SettingsLayers.ReadMachineKey(SettingsLayers.MachineSettingsRegistryPath),
            SettingsLayers.MachineSettingsSource, warn: ConsoleLogger.Warn);
        SettingsLayers.Apply(settings, SettingsLayers.ReadMachineKey(SettingsLayers.PolicyRegistryPath),
            SettingsLayers.PolicySource, warn: ConsoleLogger.Warn);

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
