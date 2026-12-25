using Cimian.Core;
using YamlDotNet.Serialization;

namespace Cimian.CLI.managedsoftwareupdate.Models;

/// <summary>
/// Represents the Cimian configuration (Config.yaml)
/// </summary>
public class CimianConfig
{
    [YamlMember(Alias = "SoftwareRepoURL")]
    public string SoftwareRepoURL { get; set; } = string.Empty;

    [YamlMember(Alias = "ClientIdentifier")]
    public string ClientIdentifier { get; set; } = string.Empty;

    /// <summary>
    /// Where client_resources zips are downloaded from, as in Munki's setting of the same
    /// name. Unset means <c>SoftwareRepoURL/client_resources</c>.
    /// </summary>
    [YamlMember(Alias = "ClientResourceURL")]
    public string? ClientResourceURL { get; set; }

    /// <summary>
    /// The client_resources zip to use ahead of the identity-based names, as in Munki's
    /// setting of the same name. <c>.zip</c> is added when it has no extension.
    /// </summary>
    [YamlMember(Alias = "ClientResourcesFilename")]
    public string? ClientResourcesFilename { get; set; }

    /// <summary>
    /// The format of the repository's catalogs and manifests: "yaml" (the default) or
    /// "plist". With plist the client asks for catalogs and manifests without an
    /// extension (Munki's layout) and parses the XML plist. The cache stays YAML either
    /// way.
    /// </summary>
    [YamlMember(Alias = "RepoFormat")]
    public string? RepoFormat { get; set; }

    /// <summary>
    /// <see cref="RepoFormat"/> as an enum value: Yaml or Plist. The value is checked
    /// when the configuration loads, so an unknown one never reaches a run.
    /// </summary>
    [YamlIgnore]
    public Cimian.Core.Services.RepoFormat RepositoryFormat
        => Cimian.Core.Services.RepoFormatParser.Parse(RepoFormat);

    /// <summary>The RepoFormat line of --show-config: the form in use.</summary>
    internal string DescribeRepoFormat()
    {
        if (string.IsNullOrWhiteSpace(RepoFormat))
            return "yaml (not set)";
        return Cimian.Core.Services.RepoFormatParser.Name(RepositoryFormat);
    }

    [YamlMember(Alias = "CachePath")]
    public string CachePath { get; set; } = CimianPaths.CacheDir;

    [YamlMember(Alias = "CatalogsPath")]
    public string CatalogsPath { get; set; } = CimianPaths.CatalogsDir;

    [YamlMember(Alias = "ManifestsPath")]
    public string ManifestsPath { get; set; } = CimianPaths.ManifestsDir;

    [YamlMember(Alias = "LogLevel")]
    public string LogLevel { get; set; } = "INFO";

    [YamlMember(Alias = "Verbose")]
    public bool Verbose { get; set; }

    [YamlMember(Alias = "Debug")]
    public bool Debug { get; set; }

    [YamlMember(Alias = "Catalogs")]
    public List<string> Catalogs { get; set; } = new();

    [YamlMember(Alias = "NoPreflight")]
    public bool NoPreflight { get; set; }

    [YamlMember(Alias = "NoPostflight")]
    public bool NoPostflight { get; set; }

    [YamlMember(Alias = "PreflightFailureAction")]
    public string PreflightFailureAction { get; set; } = "continue";

    [YamlMember(Alias = "CheckOnly")]
    public bool CheckOnly { get; set; }

    [YamlMember(Alias = "LocalOnlyManifest")]
    public string? LocalOnlyManifest { get; set; }

    [YamlMember(Alias = "AuthToken")]
    public string? AuthToken { get; set; }

    [YamlMember(Alias = "AuthUser")]
    public string? AuthUser { get; set; }

    [YamlMember(Alias = "AuthPassword")]
    public string? AuthPassword { get; set; }

    /// <summary>
    /// Extra headers sent with every request, each written "Name: value" as in Munki's
    /// setting of the same name. A request that is redirected carries them to the other
    /// host too, unless AdditionalHttpHeadersHttpsOnly is set. Authorization comes from
    /// AuthToken, AuthUser and AuthPassword, and User-Agent is fixed, so neither can be
    /// set here.
    /// </summary>
    [YamlMember(Alias = "AdditionalHttpHeaders")]
    [YamlConverter(typeof(HeaderListConverter))]
    public List<string> AdditionalHttpHeaders { get; set; } = new();

    /// <summary>
    /// When true, the repository credential and AdditionalHttpHeaders are sent only on https
    /// requests; a plain http request goes without them. Off by default, as in Munki's
    /// setting of the same name.
    /// </summary>
    [YamlMember(Alias = "AdditionalHttpHeadersHttpsOnly")]
    public bool AdditionalHttpHeadersHttpsOnly { get; set; }

    /// <summary>
    /// Connect straight to the repository, ignoring the proxy environment variables and the
    /// Windows proxy settings. Munki's key of the same name.
    /// </summary>
    [YamlMember(Alias = "IgnoreSystemProxies")]
    public bool IgnoreSystemProxies { get; set; }

    [YamlMember(Alias = "InstallerTimeout")]
    public int InstallerTimeout { get; set; } = 900; // 15 minutes default

    [YamlMember(Alias = "CacheRetentionDays")]
    public int CacheRetentionDays { get; set; } = 30;

    // sbin-installer configuration (matches Go: config.Configuration)
    [YamlMember(Alias = "SbinInstallerPath")]
    public string? SbinInstallerPath { get; set; }

    [YamlMember(Alias = "SbinInstallerTargetRoot")]
    public string? SbinInstallerTargetRoot { get; set; } = "/";

    [YamlMember(Alias = "ForceChocolatey")]
    public bool ForceChocolatey { get; set; }

    [YamlMember(Alias = "PreferSbinInstaller")]
    public bool PreferSbinInstaller { get; set; } = true;

    [YamlMember(Alias = "PkgRequireSignature")]
    public bool PkgRequireSignature { get; set; }

    /// <summary>
    /// Who may sign a .pkg when PkgRequireSignature is on: certificate thumbprints (SHA-1 or
    /// SHA-256) or full certificate subjects. Empty means no signer is accepted.
    /// </summary>
    [YamlMember(Alias = "PkgAllowedSigners")]
    public List<string> PkgAllowedSigners
    {
        get => _pkgAllowedSigners;
        set => _pkgAllowedSigners = value ?? new();
    }

    private List<string> _pkgAllowedSigners = new();

    [YamlMember(Alias = "AutoRemove")]
    public bool AutoRemove { get; set; }

    /// <summary>
    /// Master switch for install-loop prevention (LoopGuard). On by default.
    /// Set to false in config.yaml to disable loop suppression fleet-wide — admins
    /// who want packages installed every run regardless of loop heuristics can turn
    /// it off entirely. When disabled, packages are never suppressed and no backoff
    /// state is consulted; passive loop detection for reporting is unaffected.
    /// </summary>
    [YamlMember(Alias = "LoopGuardEnabled")]
    public bool LoopGuardEnabled { get; set; } = true;

    /// <summary>
    /// Longest a package can stay loop-suppressed, in days (the LoopGuard backoff cap).
    /// The top escalation tier suppresses for this long, then retries automatically — so a
    /// package stranded by a transient failure (e.g. a download outage) self-heals instead
    /// of being permanently blacklisted. Default 7. A non-positive value falls back to the
    /// default. This replaces the old indefinite (never-retry) tier.
    /// </summary>
    [YamlMember(Alias = "LoopMaxTime")]
    public int LoopMaxTime { get; set; } = 7;

    /// <summary>
    /// How often, in hours, a package flagged as non-converged (its installcheck
    /// still reports "action needed" immediately after a successful install — a
    /// proven pkgsinfo defect) is re-probed with a fresh install attempt. Between
    /// probes the package is suppressed with a message naming the defect. Default
    /// 24; capped at LoopMaxTime. Any pkgsinfo change clears the flag immediately.
    /// </summary>
    [YamlMember(Alias = "LoopReprobeHours")]
    public int LoopReprobeHours { get; set; } = 24;

    /// <summary>
    /// Master switch for unused-software removal (unused_software_removal_info).
    /// On by default — harmless fleet-wide because every package must still
    /// opt in via pkginfo, and the pass only ever touches self-serve/optional
    /// installs and orphans, never admin-manifested items.
    /// </summary>
    [YamlMember(Alias = "UsageStaleUninstallEnabled")]
    public bool UsageStaleUninstallEnabled { get; set; } = true;

    /// <summary>
    /// Global fallback for unused_software_removal_info.minimum_history_days when a package doesn't
    /// set its own: refuse stale removal on devices with less usage history.
    /// </summary>
    [YamlMember(Alias = "UsageStaleUninstallMinimumHistoryDays")]
    public int UsageStaleUninstallMinimumHistoryDays { get; set; } = 14;

    /// <summary>
    /// Skip the entire stale-usage pass when the usage source hasn't recorded
    /// anything within this many days — idle telemetry must not drive removals.
    /// </summary>
    [YamlMember(Alias = "UsageStaleUninstallMaxSourceStalenessDays")]
    public int UsageStaleUninstallMaxSourceStalenessDays { get; set; } = 7;

    // SSL client certificate authentication
    [YamlMember(Alias = "UseClientCertificate")]
    public bool UseClientCertificate { get; set; }

    [YamlMember(Alias = "ClientCertificatePath")]
    public string? ClientCertificatePath { get; set; }

    [YamlMember(Alias = "ClientCertificatePassword")]
    public string? ClientCertificatePassword { get; set; }

    [YamlMember(Alias = "ClientCertificateThumbprint")]
    public string? ClientCertificateThumbprint { get; set; }

    [YamlMember(Alias = "ClientKeyPath")]
    public string? ClientKeyPath { get; set; }

    [YamlMember(Alias = "SoftwareRepoCACertificate")]
    public string? SoftwareRepoCACertificate { get; set; }

    // Use the client certificate CN as the client identifier for manifest requests
    [YamlMember(Alias = "UseClientCertificateCNAsClientIdentifier")]
    public bool UseClientCertificateCNAsClientIdentifier { get; set; }

    // TODO: Localization / i18n — extract all hardcoded UI strings to resource files for multi-language support
    // TODO: License seat tracking — track available license seats per package (requires server-side component)

    public static readonly string ConfigPath = CimianPaths.ConfigYaml;
}

// TODO(pkg-sunset): Remove PkgBuildInfo, PkgProductInfo, PkgSignatureInfo, PkgCertificateInfo classes
/// <summary>
/// Build information extracted from .pkg packages (build-info.yaml)
/// Matches Go: extract.PkgBuildInfo
/// </summary>
public class PkgBuildInfo
{
    [YamlMember(Alias = "format_version")]
    public string? FormatVersion { get; set; }

    [YamlMember(Alias = "generator")]
    public string? Generator { get; set; }

    [YamlMember(Alias = "build_date")]
    public string? BuildDate { get; set; }

    [YamlMember(Alias = "product")]
    public PkgProductInfo? Product { get; set; }

    [YamlMember(Alias = "install_location")]
    public string? InstallLocation { get; set; }

    [YamlMember(Alias = "signature")]
    public PkgSignatureInfo? Signature { get; set; }

    // Convenience properties
    public string? ProductIdentifier => Product?.Identifier;
    public string? ProductVersion => Product?.Version;
    public string? Developer => Product?.Developer;
    public string? Architecture => Product?.Architecture;
}

/// <summary>
/// Product information within a .pkg package
/// </summary>
public class PkgProductInfo
{
    [YamlMember(Alias = "identifier")]
    public string? Identifier { get; set; }

    [YamlMember(Alias = "version")]
    public string? Version { get; set; }

    [YamlMember(Alias = "developer")]
    public string? Developer { get; set; }

    [YamlMember(Alias = "architecture")]
    public string? Architecture { get; set; }

    [YamlMember(Alias = "name")]
    public string? Name { get; set; }

    [YamlMember(Alias = "description")]
    public string? Description { get; set; }
}

/// <summary>
/// Signature information within a .pkg package
/// </summary>
public class PkgSignatureInfo
{
    [YamlMember(Alias = "algorithm")]
    public string? Algorithm { get; set; }

    [YamlMember(Alias = "hash")]
    public string? Hash { get; set; }

    [YamlMember(Alias = "package_hash")]
    public string? PackageHash { get; set; }

    [YamlMember(Alias = "signature")]
    public string? Signature { get; set; }

    [YamlMember(Alias = "signed_hash")]
    public string? SignedHash { get; set; }

    [YamlMember(Alias = "certificate")]
    public PkgCertificateInfo? Certificate { get; set; }
}

/// <summary>
/// Certificate information within a .pkg signature
/// </summary>
public class PkgCertificateInfo
{
    [YamlMember(Alias = "subject")]
    public string? Subject { get; set; }

    [YamlMember(Alias = "issuer")]
    public string? Issuer { get; set; }

    [YamlMember(Alias = "serial_number")]
    public string? SerialNumber { get; set; }

    [YamlMember(Alias = "thumbprint")]
    public string? Thumbprint { get; set; }

    [YamlMember(Alias = "not_before")]
    public string? NotBefore { get; set; }

    [YamlMember(Alias = "not_after")]
    public string? NotAfter { get; set; }
}

/// <summary>
/// Represents a manifest file
/// </summary>
public class ManifestFile
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    [YamlMember(Alias = "catalogs")]
    public List<string> Catalogs { get; set; } = new();

    [YamlMember(Alias = "included_manifests")]
    public List<string> IncludedManifests { get; set; } = new();

    [YamlMember(Alias = "managed_installs")]
    public List<string> ManagedInstalls { get; set; } = new();

    [YamlMember(Alias = "managed_uninstalls")]
    public List<string> ManagedUninstalls { get; set; } = new();

    [YamlMember(Alias = "managed_updates")]
    public List<string> ManagedUpdates { get; set; } = new();

    [YamlMember(Alias = "optional_installs")]
    public List<string> OptionalInstalls { get; set; } = new();

    [YamlMember(Alias = "managed_profiles")]
    public List<string> ManagedProfiles { get; set; } = new();

    [YamlMember(Alias = "managed_apps")]
    public List<string> ManagedApps { get; set; } = new();

    [YamlMember(Alias = "conditional_items")]
    public List<ConditionalItem> ConditionalItems { get; set; } = new();

    [YamlMember(Alias = "featured_items")]
    public List<string> FeaturedItems { get; set; } = new();

    [YamlMember(Alias = "default_installs")]
    public List<string> DefaultInstalls { get; set; } = new();
}

/// <summary>
/// Represents a conditional item in a manifest
/// </summary>
public class ConditionalItem
{
    [YamlMember(Alias = "condition")]
    public string Condition { get; set; } = string.Empty;

    [YamlMember(Alias = "managed_installs")]
    public List<string> ManagedInstalls { get; set; } = new();

    [YamlMember(Alias = "managed_uninstalls")]
    public List<string> ManagedUninstalls { get; set; } = new();

    [YamlMember(Alias = "managed_updates")]
    public List<string> ManagedUpdates { get; set; } = new();

    [YamlMember(Alias = "optional_installs")]
    public List<string> OptionalInstalls { get; set; } = new();

    /// <summary>
    /// Conditional items evaluated only when this item's condition matches, as Munki
    /// allows. Without this property the key was dropped on load and nested items
    /// never ran.
    /// </summary>
    [YamlMember(Alias = "conditional_items")]
    public List<ConditionalItem> ConditionalItems { get; set; } = new();
}

/// <summary>
/// Represents a manifest item with action type
/// </summary>
public class ManifestItem
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty; // install, update, uninstall, profile, app, optional
    public string SourceManifest { get; set; } = string.Empty;

    /// <summary>
    /// True when this item came from a manifest's optional_installs and the user's
    /// self-serve request changed its Action (install or uninstall). Optional items
    /// stay visible in the software list for their whole lifecycle — this flag lets
    /// InstallInfo keep the optional record alongside the pending action record.
    /// </summary>
    public bool PromotedFromOptional { get; set; }

    /// <summary>
    /// True when this item won deduplication as a managed_updates entry and the same
    /// name is also listed under optional_installs. The two lists are independent, so
    /// InstallInfo keeps the item's optional_installs record next to the update.
    /// </summary>
    public bool AlsoOptional { get; set; }

    /// <summary>
    /// True when this item's action was set by the user-writable
    /// SelfServeManifest (install request or promoted optional). SourceManifest
    /// keeps the server manifest that listed the item, so this flag is the only
    /// way to tell user intent from admin intent after the merge.
    /// </summary>
    public bool IsSelfServe { get; set; }

    /// <summary>
    /// True when a Self Service removal request turned this offered optional item into an
    /// uninstall. The engine still checks it is in the catalog, removable and installed.
    /// </summary>
    public bool IsSelfServeRemoval { get; set; }
    public string InstallerLocation { get; set; } = string.Empty;
    public List<string> SupportedArch { get; set; } = new();
    public List<string> ManagedInstalls { get; set; } = new();
    public List<string> ManagedUninstalls { get; set; } = new();
    public List<string> ManagedUpdates { get; set; } = new();
    public List<string> OptionalInstalls { get; set; } = new();
    public List<string> ManagedProfiles { get; set; } = new();
    public List<string> ManagedApps { get; set; } = new();
    public List<string> Catalogs { get; set; } = new();
    public List<string> Includes { get; set; } = new();
}

/// <summary>
/// Represents a catalog item with installer information
/// </summary>
public class CatalogItem
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    [YamlMember(Alias = "version")]
    public string Version { get; set; } = string.Empty;

    [YamlMember(Alias = "display_name")]
    public string? DisplayName { get; set; }

    [YamlMember(Alias = "description")]
    public string? Description { get; set; }

    [YamlMember(Alias = "category")]
    public string? Category { get; set; }

    [YamlMember(Alias = "developer")]
    public string? Developer { get; set; }

    /// <summary>
    /// Icon filename in the repo's icons directory (e.g. "AppName.png").
    /// When unset, icon sync falls back to "&lt;name&gt;.png".
    /// </summary>
    [YamlMember(Alias = "icon_name")]
    public string? IconName { get; set; }

    /// <summary>SHA-256 of the repo's icon, recorded by makecatalogs.</summary>
    [YamlMember(Alias = "icon_hash")]
    public string? IconHash { get; set; }

    [YamlMember(Alias = "installer")]
    public InstallerInfo Installer { get; set; } = new();

    /// <summary>
    /// Munki-format fallback for installer.location, read only at catalog load.
    /// <see cref="NormalizeMunkiInstallerKeys"/> copies it into the installer block when
    /// installer.location is empty; everything else reads installer.location.
    /// </summary>
    [YamlMember(Alias = "installer_item_location")]
    public string? InstallerItemLocation { get; set; }

    /// <summary>
    /// Munki-format fallback for installer.hash (SHA-256), read only at catalog load.
    /// </summary>
    [YamlMember(Alias = "installer_item_hash")]
    public string? InstallerItemHash { get; set; }

    /// <summary>
    /// Munki-format fallback for installer.size, read only at catalog load. Munki gives it
    /// in kilobytes; installer.size is in bytes.
    /// </summary>
    [YamlMember(Alias = "installer_item_size")]
    public long? InstallerItemSize { get; set; }

    /// <summary>
    /// Room the software takes once installed, in kilobytes as in Munki. Used by the
    /// free-space check when present.
    /// </summary>
    [YamlMember(Alias = "installed_size")]
    public long? InstalledSize { get; set; }

    [YamlMember(Alias = "uninstaller")]
    public List<UninstallerInfo> Uninstaller { get; set; } = new();

    [YamlMember(Alias = "supported_architectures")]
    public List<string> SupportedArch { get; set; } = new();

    [YamlMember(Alias = "requires")]
    public List<string> Requires { get; set; } = new();

    [YamlMember(Alias = "update_for")]
    public List<string> UpdateFor { get; set; } = new();

    [YamlMember(Alias = "blocking_applications")]
    public List<string> BlockingApps { get; set; } = new();

    [YamlMember(Alias = "minimum_os_version")]
    public string? MinimumOsVersion { get; set; }

    [YamlMember(Alias = "maximum_os_version")]
    public string? MaximumOsVersion { get; set; }

    [YamlMember(Alias = "minimum_cimian_version")]
    public string? MinimumCimianVersion { get; set; }

    /// <summary>
    /// A condition, written as in a manifest's conditional_items, that this computer has to
    /// meet for the item to be installed.
    /// </summary>
    [YamlMember(Alias = "installable_condition")]
    public string? InstallableCondition { get; set; }

    /// <summary>
    /// False when this computer does not meet <see cref="InstallableCondition"/>. Set by
    /// CatalogService when it loads the catalogs.
    /// </summary>
    [YamlIgnore]
    public bool InstallableConditionMet { get; set; } = true;

    [YamlMember(Alias = "check")]
    public CheckInfo Check { get; set; } = new();

    [YamlMember(Alias = "installcheck_script")]
    public string? InstallcheckScript { get; set; }

    [YamlMember(Alias = "uninstallcheck_script")]
    public string? UninstallcheckScript { get; set; }

    [YamlMember(Alias = "install_script")]
    public string? InstallScript { get; set; }

    [YamlMember(Alias = "uninstall_script")]
    public string? UninstallScript { get; set; }

    [YamlMember(Alias = "preinstall_script")]
    public string? PreinstallScript { get; set; }

    [YamlMember(Alias = "postinstall_script")]
    public string? PostinstallScript { get; set; }

    [YamlMember(Alias = "preuninstall_script")]
    public string? PreuninstallScript { get; set; }

    [YamlMember(Alias = "postuninstall_script")]
    public string? PostuninstallScript { get; set; }

    [YamlMember(Alias = "unattended_install")]
    public bool UnattendedInstall { get; set; }

    [YamlMember(Alias = "unattended_uninstall")]
    public bool UnattendedUninstall { get; set; }

    [YamlMember(Alias = "uninstallable")]
    public bool Uninstallable { get; set; } = true;

    [YamlMember(Alias = "install_window")]
    public InstallWindow? InstallWindow { get; set; }

    [YamlMember(Alias = "force_install_after_date")]
    public DateTime? ForceInstallAfterDate { get; set; }

    /// <summary>
    /// Opt-in unused-software removal (unused_software_removal_info).
    /// Requires UnattendedUninstall and an available usage data source.
    /// Null disables the feature for this package.
    /// </summary>
    [YamlMember(Alias = "unused_software_removal_info")]
    public UnusedSoftwareRemovalInfo? UnusedSoftwareRemovalInfo { get; set; }

    [YamlMember(Alias = "restart_action")]
    public string? RestartAction { get; set; }

    /// <summary>
    /// restart_action to apply when this item is removed rather than installed.
    /// Falls back to <see cref="RestartAction"/> when unset (Munki's RestartActionForUninstall).
    /// </summary>
    [YamlMember(Alias = "restart_action_for_uninstall")]
    public string? RestartActionForUninstall { get; set; }

    /// <summary>The restart_action that applies to an install, or to a removal when <paramref name="removal"/> is true.</summary>
    public string? EffectiveRestartAction(bool removal) =>
        removal && !string.IsNullOrEmpty(RestartActionForUninstall) ? RestartActionForUninstall : RestartAction;

    /// <summary>Per-item override of the fleet InstallerTimeout, in seconds, for payloads that legitimately run long.</summary>
    [YamlMember(Alias = "installer_timeout")]
    public int? InstallerTimeout { get; set; }

    [YamlMember(Alias = "version_script")]
    public string? VersionScript { get; set; }

    [YamlMember(Alias = "precache")]
    public bool Precache { get; set; }

    // OnDemand items are never considered installed and never get a ManagedInstalls
    // receipt: they re-evaluate and (re)install on every run. Used by transient nopkg
    // actions (provisioning/enrollment) that must keep running until their own script
    // flips some external state and the item drops out of the active manifest.
    [YamlMember(Alias = "OnDemand")]
    public bool OnDemand { get; set; }

    // Recurring maintenance items (idempotent nopkg scripts DESIGNED to run every
    // session — cache clears, time sync, user/account checks) legitimately re-run
    // with the same version. LoopGuard would otherwise count those repeats as an
    // install loop and suppress them with a warning (the whole recurring-script tail
    // of the loop-suppression work). This flag exempts the item from loop suppression WITHOUT OnDemand's
    // no-receipt/never-installed semantics, so the item still tracks normally.
    [YamlMember(Alias = "recurring")]
    public bool Recurring { get; set; }

    [YamlMember(Alias = "installs")]
    public List<InstallCheckItem> Installs { get; set; } = new();

    /// <summary>
    /// Content fingerprint of this catalog item, stamped by makecatalogs. Changes
    /// whenever ANY field of the pkgsinfo that reaches the catalog changes, and is what
    /// LoopGuard compares to decide that a looping package has been fixed upstream and
    /// its suppression should be cleared. Absent on catalogs written by an older
    /// makecatalogs — UpdateEngine.ComputeCatalogFingerprint then falls back to hashing
    /// the install-behavior fields locally.
    /// </summary>
    [YamlMember(Alias = "loop_fingerprint")]
    public string? LoopFingerprint { get; set; }

    /// <summary>
    /// Fills the installer block from Munki's top-level installer_item_* keys where it
    /// has no value of its own. The installer block is the schema, so a value it already
    /// has is never overwritten. Called once when a catalog is loaded.
    /// </summary>
    public void NormalizeMunkiInstallerKeys()
    {
        Installer ??= new InstallerInfo();

        if (string.IsNullOrEmpty(Installer.Location) && !string.IsNullOrEmpty(InstallerItemLocation))
            Installer.Location = InstallerItemLocation;

        if (string.IsNullOrEmpty(Installer.Hash) && !string.IsNullOrEmpty(InstallerItemHash))
            Installer.Hash = InstallerItemHash;

        if (Installer.Size == null && InstallerItemSize != null)
            Installer.Size = InstallerItemSize * 1024;
    }

    public bool IsUninstallable() => Uninstallable && (
        Uninstaller.Count > 0
        || Check.Registry.Name != null
        // exe-based app installers (NSIS, Inno, etc.) register their own
        // uninstaller in the Windows uninstall registry, so the engine can remove
        // them via that UninstallString without an explicit uninstaller block.
        // This is the removal *mechanism* — orthogonal to unattended_uninstall,
        // which only governs whether removal may run silently in the background.
        // An admin opts a package out of removal entirely with `uninstallable: false`.
        || string.Equals(Installer?.Type, "exe", StringComparison.OrdinalIgnoreCase)
        // Self-uninstallable MSI (canonical): installs[] entry of type=msi with a
        // ProductCode. EffectiveType() handles both explicit type=msi and typeless
        // entries that carry product_code/upgrade_code so a hand-written pkginfo
        // is treated consistently across status, verify, and uninstall paths.
        || Installs.Any(i =>
            i.EffectiveType() == "msi" && !string.IsNullOrEmpty(i.ProductCode))
        // Any MSI is removable, declared product_code or not. An MSI registers
        // itself with Windows Installer by definition, so the code is always
        // discoverable at removal time: UninstallAsync falls back to the app's
        // registry UninstallString, which for an MSI is literally
        // `MsiExec.exe /X{ProductCode}`. Requiring the admin to restate a GUID
        // the system can already read was the bug -- hand-written and
        // Studio-authored pkginfos silently lost removal, while cimiimport ones
        // worked, for no reason the author could see. This clause also subsumes
        // the legacy `installer.product_code` shape.
        || string.Equals(Installer?.Type, "msi", StringComparison.OrdinalIgnoreCase)
        // A script-removable package: uninstall_script is a real removal
        // mechanism executed by UninstallAsync, so it must count here too --
        // without it that branch is unreachable, which is the whole removal
        // story for `type: ps1` packages that have no registry uninstall entry.
        || !string.IsNullOrWhiteSpace(UninstallScript)
        // Self-uninstallable MSIX: installs-array entry of type msix/appx with a
        // usable identity_name. Without identity_name, UninstallAsync can't
        // synthesize an uninstaller — so in that case this clause must be false.
        || Installs.Any(i =>
            (i.EffectiveType() == "msix" || i.EffectiveType() == "appx")
            && !string.IsNullOrWhiteSpace(i.IdentityName)));
}

/// <summary>
/// Unused-software removal opt-in. The dict carries removal_days plus the
/// absolute executable paths whose recorded usage gates removal.
/// </summary>
public class UnusedSoftwareRemovalInfo
{
    /// <summary>
    /// Uninstall when none of the tracked executables have been used for
    /// this many days. &lt;= 0 disables the feature for this package.
    /// </summary>
    [YamlMember(Alias = "removal_days")]
    public int? RemovalDays { get; set; }

    /// <summary>
    /// Executable paths whose usage gates removal. When empty, the client
    /// falls back to .exe entries in the installs array.
    /// </summary>
    [YamlMember(Alias = "paths")]
    public List<string>? Paths { get; set; }

    /// <summary>
    /// Cimian extension: minimum days of usage history required on the device
    /// before removal may act. Null defers to the global default.
    /// </summary>
    [YamlMember(Alias = "minimum_history_days")]
    public int? MinimumHistoryDays { get; set; }
}

/// <summary>
/// Defines a time window during which installation is allowed.
/// If omitted, no time restriction applies.
/// </summary>
public class InstallWindow
{
    [YamlMember(Alias = "start")]
    public string Start { get; set; } = string.Empty;

    [YamlMember(Alias = "end")]
    public string End { get; set; } = string.Empty;

    [YamlMember(Alias = "weekdays")]
    public List<string>? Weekdays { get; set; }

    /// <summary>
    /// Returns true if the given time falls within this install window.
    /// Start is inclusive, end is exclusive. Overnight wrapping (start > end) is supported.
    /// If Weekdays is set, the day of week must also match.
    /// </summary>
    public bool IsWithinWindow(DateTime now)
    {
        if (!TimeSpan.TryParse(Start, out var startTime) || !TimeSpan.TryParse(End, out var endTime))
            return true; // Invalid config = no restriction (fail-open)

        // Check weekday filter
        if (Weekdays is { Count: > 0 })
        {
            // For overnight windows (start > end), times after midnight belong to the
            // previous day's window. Check yesterday's abbreviation in that case.
            var isOvernight = startTime > endTime;
            var inAfterMidnightPortion = isOvernight && now.TimeOfDay < endTime;
            var checkDay = inAfterMidnightPortion ? now.AddDays(-1) : now;

            var dayAbbrev = checkDay.DayOfWeek switch
            {
                DayOfWeek.Monday => "Mon",
                DayOfWeek.Tuesday => "Tue",
                DayOfWeek.Wednesday => "Wed",
                DayOfWeek.Thursday => "Thu",
                DayOfWeek.Friday => "Fri",
                DayOfWeek.Saturday => "Sat",
                DayOfWeek.Sunday => "Sun",
                _ => ""
            };
            if (!Weekdays.Any(d => d.Equals(dayAbbrev, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        var timeOfDay = now.TimeOfDay;

        if (startTime <= endTime)
        {
            // Normal window: e.g. 04:00-06:00
            return timeOfDay >= startTime && timeOfDay < endTime;
        }
        else
        {
            // Overnight wrap: e.g. 22:00-06:00
            return timeOfDay >= startTime || timeOfDay < endTime;
        }
    }

    public override string ToString() => $"{Start}-{End}";
}

/// <summary>
/// Install check item - used to verify installation by checking files, MSI product codes, or directories
/// </summary>
public class InstallCheckItem
{
    [YamlMember(Alias = "type")]
    public string Type { get; set; } = string.Empty; // "file", "msi", "directory", "msix"

    [YamlMember(Alias = "path")]
    public string? Path { get; set; }

    [YamlMember(Alias = "md5checksum")]
    public string? Md5Checksum { get; set; }

    [YamlMember(Alias = "version")]
    public string? Version { get; set; }

    [YamlMember(Alias = "product_code")]
    public string? ProductCode { get; set; }

    [YamlMember(Alias = "upgrade_code")]
    public string? UpgradeCode { get; set; }

    /// <summary>
    /// ARP (Add/Remove Programs) DisplayName fallback for wrapper MSIs (empty
    /// File table; payload installed by an embedded setup.exe, e.g. Mozilla
    /// Firefox). Such products may not keep their Windows Installer
    /// registration, so when the declared ProductCode/UpgradeCode lookups miss,
    /// status checks and post-install verification fall back to a substring
    /// match against Uninstall-hive DisplayNames. Opt-in per entry — emitted by
    /// cimiimport only for wrapper-shaped MSIs, so codes stay authoritative for
    /// normal MSIs (no fuzzy matching of unrelated products).
    /// </summary>
    [YamlMember(Alias = "display_name")]
    public string? DisplayName { get; set; }

    /// <summary>MSIX/APPX package identity name (from AppxManifest Identity/@Name)</summary>
    [YamlMember(Alias = "identity_name")]
    public string? IdentityName { get; set; }

    /// <summary>
    /// Optional absolute path to the primary executable installed by this MSI.
    /// When set, MSI verification also checks that this file's FileVersion is
    /// >= the catalog version, even after the ARP/UpgradeCode registry check
    /// passes. Catches silent file overwrites where another installer lays
    /// older binaries on top of a current MSI without updating the ARP entry.
    /// </summary>
    [YamlMember(Alias = "key_path")]
    public string? KeyPath { get; set; }

    /// <summary>
    /// Returns the lowercased install-check type. When the YAML omits `type:`,
    /// infer it from which identity field is set so a hand-written entry like
    /// `{product_code: ..., upgrade_code: ...}` is treated as an MSI rather than
    /// silently skipped by the consumer's switch.
    /// </summary>
    public string EffectiveType()
    {
        if (!string.IsNullOrWhiteSpace(Type))
            return Type.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(IdentityName))
            return "msix";
        if (!string.IsNullOrWhiteSpace(ProductCode) || !string.IsNullOrWhiteSpace(UpgradeCode))
            return "msi";
        if (!string.IsNullOrWhiteSpace(Path))
            return "file";
        return string.Empty;
    }
}

/// <summary>
/// Installer information
/// </summary>
public class InstallerInfo
{
    [YamlMember(Alias = "location")]
    public string Location { get; set; } = string.Empty;

    [YamlMember(Alias = "type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Command-line switches (Windows-style with / prefix)
    /// Used by InnoSetup and other Windows installers
    /// </summary>
    [YamlMember(Alias = "switches")]
    public List<string> Switches { get; set; } = new();

    /// <summary>
    /// Command-line flags (Unix-style with - or -- prefix)
    /// </summary>
    [YamlMember(Alias = "flags")]
    public List<string> Flags { get; set; } = new();
    /// <summary>Additional process exit codes to treat as a successful install, beyond 0, 3010 and 1641 (e.g. an installer that returns 2 for "installed, reboot recommended").</summary>
    [YamlMember(Alias = "success_codes")]
    public List<int>? SuccessCodes { get; set; }

    /// <summary>
    /// Subcommand placed before flags/switches (e.g., "install")
    /// Used by EXE installers that require a verb/subcommand like: setup.exe install --silent
    /// </summary>
    [YamlMember(Alias = "subcommand")]
    public string? Subcommand { get; set; }

    /// <summary>
    /// Generic command-line arguments
    /// </summary>
    [YamlMember(Alias = "args")]
    public List<string> Args { get; set; } = new();

    /// <summary>
    /// The same list under the name the authoring tools write. Used when args is empty.
    /// </summary>
    [YamlMember(Alias = "arguments")]
    public List<string>? Arguments { get; set; }

    [YamlMember(Alias = "hash")]
    public string? Hash { get; set; }

    [YamlMember(Alias = "size")]
    public long? Size { get; set; }

    /// <summary>MSI ProductCode from the .msi (authoritative install identity per version).</summary>
    [YamlMember(Alias = "product_code")]
    public string? ProductCode { get; set; }

    /// <summary>MSI UpgradeCode from the .msi (stable across versions; used to detect outdated installs).</summary>
    [YamlMember(Alias = "upgrade_code")]
    public string? UpgradeCode { get; set; }

    /// <summary>
    /// Custom temporary directory for package extraction
    /// Use shorter paths like C:\Temp to avoid Windows MAX_PATH (260 char) limit issues
    /// </summary>
    [YamlMember(Alias = "temp_dir")]
    public string? TempDir { get; set; }

    /// <summary>
    /// Gets all command-line arguments combined (subcommand + switches + flags + args)
    /// Normalizes switches and flags to ensure proper prefixes:
    /// - Subcommand: placed first, passed through as-is (e.g., "install")
    /// - Switches: ensures / prefix (accepts both "VERYSILENT" and "/VERYSILENT")
    /// - Flags: ensures - or -- prefix (accepts both "quiet" and "--quiet")
    /// - Args: passed through as-is; arguments stands in when args is empty
    /// </summary>
    public List<string> GetAllArgs()
    {
        var allArgs = new List<string>();
        
        // Subcommand goes first (e.g., "install" before any flags)
        if (!string.IsNullOrEmpty(Subcommand))
            allArgs.Add(Subcommand);
        
        // Process switches - ensure / prefix
        foreach (var sw in Switches)
        {
            allArgs.Add(NormalizeSwitch(sw));
        }
        
        // Process flags - ensure - or -- prefix
        foreach (var flag in Flags)
        {
            allArgs.Add(NormalizeFlag(flag));
        }
        
        // Args are passed through as-is
        allArgs.AddRange(Args is { Count: > 0 } ? Args : Arguments ?? []);
        
        return allArgs;
    }

    /// <summary>
    /// Normalizes a switch to ensure it has a / prefix
    /// Supports both "VERYSILENT" and "/VERYSILENT" input formats
    /// </summary>
    private static string NormalizeSwitch(string sw)
    {
        if (string.IsNullOrWhiteSpace(sw))
            return sw;
        
        var trimmed = sw.Trim();
        
        // Already has / prefix - use as-is
        if (trimmed.StartsWith('/'))
            return trimmed;
        
        // Add / prefix
        return "/" + trimmed;
    }

    /// <summary>
    /// Normalizes a flag to ensure it has a - or -- prefix
    /// Supports both "quiet" and "--quiet" input formats
    /// Uses -- for flags longer than 1 character, - for single char
    /// </summary>
    private static string NormalizeFlag(string flag)
    {
        if (string.IsNullOrWhiteSpace(flag))
            return flag;
        
        var trimmed = flag.Trim();
        
        // Already has - or -- prefix - use as-is
        if (trimmed.StartsWith('-'))
            return trimmed;
        
        // Determine prefix based on flag length (single char = -, otherwise --)
        // Handle flags with = or space (e.g., "mode=silent" -> "--mode=silent")
        var flagName = trimmed.Split('=', ' ')[0];
        var prefix = flagName.Length == 1 ? "-" : "--";
        
        return prefix + trimmed;
    }
}

/// <summary>
/// Uninstaller information
/// </summary>
public class UninstallerInfo
{
    [YamlMember(Alias = "type")]
    public string Type { get; set; } = string.Empty;

    [YamlMember(Alias = "product_code")]
    public string? ProductCode { get; set; }

    [YamlMember(Alias = "command")]
    public string? Command { get; set; }

    /// <summary>MSIX/APPX package identity name (from AppxManifest Identity/@Name). Used to resolve PackageFullName at uninstall.</summary>
    [YamlMember(Alias = "identity_name")]
    public string? IdentityName { get; set; }

    /// <summary>
    /// Command-line switches (Windows-style with / prefix)
    /// </summary>
    [YamlMember(Alias = "switches")]
    public List<string> Switches { get; set; } = new();

    /// <summary>
    /// Command-line flags (Unix-style with - or -- prefix)
    /// </summary>
    [YamlMember(Alias = "flags")]
    public List<string> Flags { get; set; } = new();

    /// <summary>
    /// Subcommand placed before flags/switches (e.g., "uninstall")
    /// </summary>
    [YamlMember(Alias = "subcommand")]
    public string? Subcommand { get; set; }

    /// <summary>
    /// Generic command-line arguments
    /// </summary>
    [YamlMember(Alias = "args")]
    public List<string> Args { get; set; } = new();

    /// <summary>
    /// Gets all command-line arguments combined (subcommand + switches + flags + args)
    /// Normalizes switches and flags to ensure proper prefixes:
    /// - Subcommand: placed first, passed through as-is
    /// - Switches: ensures / prefix (accepts both "SILENT" and "/SILENT")
    /// - Flags: ensures - or -- prefix (accepts both "force" and "--force")
    /// - Args: passed through as-is
    /// </summary>
    public List<string> GetAllArgs()
    {
        var allArgs = new List<string>();
        
        // Subcommand goes first
        if (!string.IsNullOrEmpty(Subcommand))
            allArgs.Add(Subcommand);
        
        // Process switches - ensure / prefix
        foreach (var sw in Switches)
        {
            allArgs.Add(NormalizeSwitch(sw));
        }
        
        // Process flags - ensure - or -- prefix
        foreach (var flag in Flags)
        {
            allArgs.Add(NormalizeFlag(flag));
        }
        
        // Args are passed through as-is
        allArgs.AddRange(Args);
        
        return allArgs;
    }

    /// <summary>
    /// Normalizes a switch to ensure it has a / prefix
    /// </summary>
    private static string NormalizeSwitch(string sw)
    {
        if (string.IsNullOrWhiteSpace(sw))
            return sw;
        
        var trimmed = sw.Trim();
        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    /// <summary>
    /// Normalizes a flag to ensure it has a - or -- prefix
    /// </summary>
    private static string NormalizeFlag(string flag)
    {
        if (string.IsNullOrWhiteSpace(flag))
            return flag;
        
        var trimmed = flag.Trim();
        if (trimmed.StartsWith('-'))
            return trimmed;
        
        var flagName = trimmed.Split('=', ' ')[0];
        var prefix = flagName.Length == 1 ? "-" : "--";
        return prefix + trimmed;
    }
}

/// <summary>
/// Check information for installation status
/// </summary>
public class CheckInfo
{
    [YamlMember(Alias = "registry")]
    public RegistryCheck Registry { get; set; } = new();

    [YamlMember(Alias = "file")]
    public FileCheck? File { get; set; }

    [YamlMember(Alias = "script")]
    public string? Script { get; set; }
}

/// <summary>
/// Registry check information
/// </summary>
public class RegistryCheck
{
    [YamlMember(Alias = "name")]
    public string? Name { get; set; }

    [YamlMember(Alias = "version")]
    public string? Version { get; set; }

    [YamlMember(Alias = "path")]
    public string? Path { get; set; }

    [YamlMember(Alias = "value")]
    public string? Value { get; set; }
}

/// <summary>
/// File check information
/// </summary>
public class FileCheck
{
    [YamlMember(Alias = "path")]
    public string Path { get; set; } = string.Empty;

    [YamlMember(Alias = "version")]
    public string? Version { get; set; }

    [YamlMember(Alias = "hash")]
    public string? Hash { get; set; }
}

/// <summary>
/// Catalog wrapper for YAML parsing
/// </summary>
public class CatalogWrapper
{
    [YamlMember(Alias = "items")]
    public List<CatalogItem> Items { get; set; } = new();
}

/// <summary>
/// Session summary for logging
/// </summary>
public class SessionSummary
{
    public int TotalActions { get; set; }
    public int Installs { get; set; }
    public int Updates { get; set; }
    public int Removals { get; set; }
    public int Successes { get; set; }
    public int Failures { get; set; }
    public List<string> PackagesHandled { get; set; } = new();
}

/// <summary>
/// Status check result with comprehensive reason tracking
/// </summary>
public class StatusCheckResult
{
    /// <summary>Status string: "installed", "pending", "error", "unknown"</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Human-readable reason for the status</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Machine-readable status reason code.
    /// See Cimian.Core.Models.StatusReasonCode for all values.
    /// </summary>
    public string ReasonCode { get; set; } = string.Empty;

    /// <summary>
    /// Detection method used to determine status.
    /// See Cimian.Core.Models.DetectionMethod for all values.
    /// </summary>
    public string DetectionMethod { get; set; } = string.Empty;

    /// <summary>Currently installed version, if known</summary>
    public string? InstalledVersion { get; set; }

    /// <summary>Target version from catalog</summary>
    public string? TargetVersion { get; set; }

    /// <summary>Whether action is needed</summary>
    public bool NeedsAction { get; set; }

    /// <summary>
    /// True if the item is already installed but needs an update (version mismatch, etc.)
    /// False if the item is not installed at all (new install)
    /// </summary>
    public bool IsUpdate { get; set; }

    /// <summary>Error if status check failed</summary>
    public Exception? Error { get; set; }
}
