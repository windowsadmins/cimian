using System.Runtime.InteropServices;
using System.Text.Json;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.Core;
using Cimian.Core.Models;
using Cimian.Core.Services;
using Cimian.Core.Version;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;
using SessionPackageInfo = Cimian.Core.Models.SessionPackageInfo;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// Main orchestration service for managed software updates
/// Coordinates all the other services to perform updates
/// Migrated from Go cmd/managedsoftwareupdate/main.go
/// </summary>
public partial class UpdateEngine : IDisposable
{
    // ANSI color codes (matching Go logging colors)
    private const string ColorReset = "\x1b[0m";
    private const string ColorRed = "\x1b[31m";
    private const string ColorGreen = "\x1b[32m";
    private const string ColorYellow = "\x1b[33m";
    private const string ColorBlue = "\x1b[34m";
    private const string ColorCyan = "\x1b[36m";

    private CimianConfig _config;
    private readonly ConfigurationService _configService;
    private ManifestService _manifestService;
    private CatalogService _catalogService;
    private DownloadService _downloadService;
    private InstallerService _installerService;
    private readonly StatusService _statusService;
    private readonly ScriptService _scriptService;
    private StatusReporter? _statusReporter;
    private SessionLogger? _sessionLogger;
    private LoopGuard? _loopGuard;

    // Cancelled when the GUI sends a stop command over the status connection.
    // Checked between items so a user cancel aborts gracefully, never mid-install.
    private readonly CancellationTokenSource _userStop = new();

    private int _verbosity;
    private bool _isBootstrap;
    private bool _checkOnly;
    private bool _installOnly;
    private bool _auto;
    private bool _showStatus;
    private bool _restartNeeded;
    private bool _logoutNeeded;

    // Store for managed items tracking (for status table)
    private List<ManifestItem> _allManifestItems = new();
    private Dictionary<string, CatalogItem> _catalogMap = new();

    /// <summary>Opens the SelfServeManifest.yaml whose removals are consumed; tests open a temp file instead.</summary>
    internal Func<SelfServiceManifestService> CreateSelfServeManifestService { get; init; } = () => new SelfServiceManifestService();

    // The file this run was started with, so a reload after preflight reads the same one.
    private readonly string _configPath;

    public UpdateEngine(CimianConfig config, string? configPath = null)
    {
        _config = config;
        _configPath = configPath ?? CimianConfig.ConfigPath;
        _configService = new ConfigurationService();
        _manifestService = new ManifestService(config);
        _catalogService = new CatalogService(config);
        _downloadService = new DownloadService(config);
        _installerService = new InstallerService(config);
        _statusService = new StatusService();
        _scriptService = new ScriptService();

        // Enable ANSI color support on Windows console
        EnableAnsiColors();
    }

    /// <summary>For tests: an engine whose status checks run through <paramref name="statusService"/>.</summary>
    internal UpdateEngine(CimianConfig config, StatusService statusService) : this(config)
    {
        _statusService = statusService;
    }

    /// <summary>
    /// Computes the LoopGuard catalog fingerprint for an item. If it changes, LoopGuard
    /// clears the package's loop suppression — the admin may have fixed the root cause.
    ///
    /// <para>
    /// The authoritative value is <c>loop_fingerprint</c>, stamped per item by
    /// makecatalogs over the item's whole catalog content, so any pkgsinfo edit that
    /// reaches the fleet clears the loop. Only when the catalog predates that field
    /// (older, version-pinned makecatalogs) do we fall back to hashing the
    /// install-behavior fields here — a hand-picked list that misses fixes to
    /// product_code/upgrade_code, blocking_applications and the like, which is exactly
    /// why the server-side stamp exists.
    /// </para>
    /// </summary>
    internal static string ComputeCatalogFingerprint(CatalogItem item)
    {
        var sb = new System.Text.StringBuilder(512);

        if (!string.IsNullOrWhiteSpace(item.LoopFingerprint))
        {
            sb.Append(item.LoopFingerprint);
            sb.Append('|');
            sb.Append(VersionService.GetRunningAgentVersion());
            return LoopGuard.ComputeFingerprint(sb.ToString());
        }

        sb.Append(item.Version);
        sb.Append('|');
        sb.Append(item.InstallcheckScript ?? "");
        sb.Append('|');
        sb.Append(item.InstallScript ?? "");
        sb.Append('|');
        sb.Append(item.PostinstallScript ?? "");
        sb.Append('|');
        sb.Append(item.PreinstallScript ?? "");
        sb.Append('|');
        sb.Append(item.Installer?.Hash ?? "");
        sb.Append('|');
        sb.Append(item.Installer?.Location ?? "");
        sb.Append('|');
        sb.Append(item.Installer?.Type ?? "");
        sb.Append('|');
        // Installer arguments change how the install runs as much as a script edit
        // does: adding a quiet switch to an installer whose silent run hung is a fix
        // the loop has to see, or it never retries with it.
        sb.Append(string.Join('\n', item.Installer?.Switches ?? []));
        sb.Append(':');
        sb.Append(string.Join('\n', item.Installer?.Flags ?? []));
        sb.Append(':');
        sb.Append(string.Join('\n', item.Installer?.Args ?? []));
        sb.Append(':');
        sb.Append(item.Installer?.Subcommand ?? "");
        sb.Append(':');
        sb.Append(string.Join(',', item.Installer?.SuccessCodes ?? []));
        sb.Append('|');
        // Serialize installs array — covers path, md5, version, product_code changes
        if (item.Installs?.Count > 0)
        {
            foreach (var inst in item.Installs)
            {
                sb.Append(inst.Type);
                sb.Append(':');
                sb.Append(inst.Path ?? "");
                sb.Append(':');
                sb.Append(inst.Md5Checksum ?? "");
                sb.Append(':');
                sb.Append(inst.Version ?? "");
                sb.Append(':');
                sb.Append(inst.ProductCode ?? "");
                sb.Append(';');
            }
        }
        sb.Append('|');
        // Serialize check info — covers registry name/version/path and file/script checks
        sb.Append(item.Check?.Registry?.Name ?? "");
        sb.Append(':');
        sb.Append(item.Check?.Registry?.Version ?? "");
        sb.Append(':');
        sb.Append(item.Check?.Registry?.Path ?? "");
        sb.Append(':');
        sb.Append(item.Check?.File?.Path ?? "");
        sb.Append(':');
        sb.Append(item.Check?.File?.Version ?? "");
        sb.Append(':');
        sb.Append(item.Check?.File?.Hash ?? "");
        sb.Append(':');
        sb.Append(item.Check?.Script ?? "");
        sb.Append('|');
        // Running agent version: a Cimian client update may itself be the fix for a
        // loop (installer semantics, detection logic — e.g. the packed-GUID MSI
        // detection bug). Folding it in means every client update auto-clears all
        // suppressions once, fleet-wide, on the first post-update run — without
        // this, a client-side fix could never break through standing suppression
        // and an MDM-side clear was the only way out.
        sb.Append(VersionService.GetRunningAgentVersion());

        return LoopGuard.ComputeFingerprint(sb.ToString());
    }

    /// <summary>
    /// Whether this computer meets the item's installable_condition, evaluated when the
    /// catalogs were loaded.
    /// </summary>
    internal static bool MeetsInstallableCondition(CatalogItem item, out string reason, out string reasonCode)
    {
        reason = string.Empty;
        reasonCode = string.Empty;
        if (item.InstallableConditionMet)
            return true;

        reason = $"this computer does not meet installable_condition: {item.InstallableCondition}";
        reasonCode = StatusReasonCode.InstallableConditionNotMet;
        return false;
    }

    internal static bool IsEligibleForOsVersion(CatalogItem item, out string reason, out string reasonCode)
    {
        reason = string.Empty;
        reasonCode = string.Empty;

        var min = item.MinimumOsVersion;
        var max = item.MaximumOsVersion;
        if (string.IsNullOrWhiteSpace(min) && string.IsNullOrWhiteSpace(max))
            return true;

        var current = Cimian.Core.Version.VersionService.GetCurrentOsVersion();

        if (!string.IsNullOrWhiteSpace(min) &&
            Cimian.Core.Version.VersionService.CompareOsVersion(current, min) < 0)
        {
            reason = $"requires OS {min} or newer, running {current}";
            reasonCode = StatusReasonCode.OsVersionTooOld;
            return false;
        }

        if (!string.IsNullOrWhiteSpace(max) &&
            Cimian.Core.Version.VersionService.CompareOsVersion(current, max) > 0)
        {
            reason = $"requires OS {max} or older, running {current}";
            reasonCode = StatusReasonCode.OsVersionTooNew;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Enable ANSI escape codes for colored output on Windows console
    /// </summary>
    private static void EnableAnsiColors()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        try
        {
            // Enable virtual terminal processing for stdout
            var handle = GetStdHandle(-11); // STD_OUTPUT_HANDLE
            if (handle != IntPtr.Zero && GetConsoleMode(handle, out uint mode))
            {
                mode |= 0x0004; // ENABLE_VIRTUAL_TERMINAL_PROCESSING
                SetConsoleMode(handle, mode);
            }

            // Enable virtual terminal processing for stderr
            handle = GetStdHandle(-12); // STD_ERROR_HANDLE
            if (handle != IntPtr.Zero && GetConsoleMode(handle, out mode))
            {
                mode |= 0x0004;
                SetConsoleMode(handle, mode);
            }
        }
        catch
        {
            // Ignore errors - colors just won't work
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    /// <summary>
    /// Runs the update process with the specified options
    /// </summary>
    public async Task<int> RunAsync(
        bool checkOnly = false,
        bool installOnly = false,
        bool auto = false,
        bool bootstrap = false,
        int verbosity = 0,
        string? manifestTarget = null,
        string? localManifest = null,
        bool skipPreflight = false,
        bool skipPostflight = false,
        bool showStatus = false,
        int statusPort = StatusReporter.DefaultPort,
        IEnumerable<string>? itemFilter = null,
        CancellationToken cancellationToken = default)
    {
        // Create item filter service (Go parity: pkg/filter)
        var itemFilterService = new ItemFilterService(itemFilter);
        
        _postflightStarted = false;
        _checkOnly = checkOnly;
        _installOnly = installOnly;
        _auto = auto;
        _isBootstrap = bootstrap || StatusService.IsBootstrapMode();
        _verbosity = verbosity;
        _showStatus = showStatus;

        // Initialize loop guard for install loop prevention. Admins can disable it
        // fleet-wide via LoopGuardEnabled: false in config.yaml. The startup notice
        // is emitted further down, once ConsoleLogger.Verbosity is set and the
        // SessionLogger is attached, so it actually reaches the console and run.log.
        var loopGuardDisabled = !_config.LoopGuardEnabled;
        _loopGuard = new LoopGuard(_isBootstrap, disabled: loopGuardDisabled, maxSuppressionDays: _config.LoopMaxTime);

        // Track session duration for run.log summary
        var sessionStopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Set global verbosity for ConsoleLogger
        ConsoleLogger.Verbosity = verbosity;

        // Initialize status reporter if --show-status is set
        if (_showStatus)
        {
            _statusReporter = new StatusReporter(verbosity, statusPort);
            // GUI Cancel button: stop gracefully before the next item.
            _statusReporter.StopRequested += () => _userStop.Cancel();
            _statusReporter.TryConnect();
        }

        // Initialize session logger for structured logging (Go parity: pkg/logging)
        // This creates timestamped directories in C:\ProgramData\ManagedInstalls\logs
        // and writes to reports directory for external monitoring tools
        var runType = _isBootstrap ? "bootstrap" : 
                      _auto ? "auto" : 
                      _checkOnly ? "checkonly" : 
                      _installOnly ? "installonly" : "manual";
        
        _sessionLogger = new SessionLogger();
        var sessionId = _sessionLogger.StartSession(runType, new Dictionary<string, object>
        {
            ["verbosity"] = verbosity,
            ["bootstrap"] = _isBootstrap,
            ["check_only"] = checkOnly,
            ["install_only"] = installOnly,
            ["auto"] = auto,
            ["show_status"] = showStatus,
            ["skip_preflight"] = skipPreflight,
            ["skip_postflight"] = skipPostflight,
            ["manifest_target"] = manifestTarget ?? "",
            ["local_manifest"] = localManifest ?? "",
            ["client_identifier"] = _config.ClientIdentifier
        });
        _loopGuard.SetCurrentSession(_sessionLogger.SessionDir);
        
        // Bridge ConsoleLogger → SessionLogger so all output goes to log files
        ConsoleLogger.SetSessionLogger(_sessionLogger);
        
        // Pass session logger to services for structured logging
        _installerService.SetSessionLogger(_sessionLogger);
        
        _sessionLogger.Log("INFO", $"Session started: {sessionId}");
        _sessionLogger.Log("INFO", $"Run type: {runType}");

        // Anything a package's install scripts wrote out-of-band since the last run -
        // an install performed outside this client, or a session that died before it
        // could collect them - belongs in this log rather than in a file nothing reads.
        _installerService.EmitPendingPackageScriptOutput();

        // Now that verbosity is set and the SessionLogger is attached, surface the
        // LoopGuard kill-switch so it reaches both the console and run.log.
        if (loopGuardDisabled)
            ConsoleLogger.Info("LoopGuard disabled by config (LoopGuardEnabled: false) — install-loop suppression is off");

        try
        {
            // Report initial status
            ReportStatus("Checking for updates...");
            ReportDetail("Initializing...");

            // Go parity: Always print header to run.log; console display is gated by verbosity
            PrintVerboseHeader();

            // Check admin privileges
            if (!StatusService.IsAdministrator())
            {
                ReportError("Administrative access required");
                ConsoleLogger.Error("Administrative access required.");
                return 1;
            }

            // Ensure directories exist
            _configService.EnsureDirectoriesExist(_config);

            // Clean pre-run directories
            CleanManifestsAndCatalogsPreRun();

            // Run preflight unless skipped
            if (!skipPreflight && !_config.NoPreflight)
            {
                LogInfo("----------------------------------------------------------------------");
                LogInfo("PREFLIGHT EXECUTION");
                LogInfo("----------------------------------------------------------------------");
                ReportDetail("Running preflight script...");
                var (preflightSuccess, preflightOutput) = await _scriptService.RunPreflightAsync(cancellationToken);
                
                // Note: ExecuteScriptFileAsync already streams output to console in real-time.
                // Do NOT print preflightOutput again here or the output appears twice.
                
                if (!preflightSuccess)
                {
                    HandlePreflightFailure(preflightOutput);
                }

                // Reload configuration after preflight - preflight script may have updated config
                // preflight sets SoftwareRepoURL, ClientIdentifier, etc.
                _config = _configService.LoadConfig(_configPath);
                
                // Command-line verbosity still outranks whatever the reload read
                ConfigurationService.ApplyCommandLineVerbosity(_config, verbosity);
                
                // Preflight may have changed the repo URL or client cert. Build the
                // replacements first so a failed reload leaves the current clients
                // in place, then dispose the previous ones. The client certificate is
                // shared, so it is reloaded only if its file setting changed.
                var manifestService = new ManifestService(_config);
                var catalogService = new CatalogService(_config);
                var downloadService = new DownloadService(_config);
                var previousManifest = _manifestService;
                var previousCatalog = _catalogService;
                var previousDownload = _downloadService;
                _manifestService = manifestService;
                _catalogService = catalogService;
                _downloadService = downloadService;
                previousManifest.Dispose();
                previousCatalog.Dispose();
                previousDownload.Dispose();
                _installerService = new InstallerService(_config);
                _installerService.SetSessionLogger(_sessionLogger);
            }

            // Go parity: Always log system configuration to run.log
            PrintSystemConfiguration();
            
            LogInfo("----------------------------------------------------------------------");
            LogInfo("MANIFEST RETRIEVAL");
            LogInfo("----------------------------------------------------------------------");
            ReportDetail("Retrieving manifests...");
            LogInfo("Retrieving manifests...");
            List<ManifestItem> manifestItems;

            if (!string.IsNullOrEmpty(localManifest))
            {
                manifestItems = _manifestService.LoadLocalOnlyManifest(localManifest);
            }
            else if (!string.IsNullOrEmpty(manifestTarget))
            {
                manifestItems = await _manifestService.LoadSpecificManifestAsync(manifestTarget);
            }
            else
            {
                manifestItems = await _manifestService.GetManifestItemsAsync();
            }

            // Go parity: pkg/status.DeduplicateManifestItems - deduplicate before processing
            var rawCount = manifestItems.Count;
            // Kept from before the lists are merged, where another action can hide it.
            _mandatedNames = MandatedNames(manifestItems);
            manifestItems = _manifestService.DeduplicateItems(manifestItems);
            if (manifestItems.Count < rawCount)
            {
                LogInfo($"Deduplicated manifest items: {rawCount} → {manifestItems.Count}");
            }

            LogInfo($"Retrieved {manifestItems.Count} manifest items");
            _allManifestItems = manifestItems;

            // Download and load catalogs
            LogInfo("----------------------------------------------------------------------");
            LogInfo("CATALOG LOADING");
            LogInfo("----------------------------------------------------------------------");
            ReportDetail("Loading catalogs...");
            LogInfo("Loading catalogs...");
            var catalogMap = await _catalogService.LoadCatalogsAsync(_manifestService.EvaluateCondition);
            _catalogMap = catalogMap;
            LogInfo($"Loaded {catalogMap.Count} catalog items");

            // Validate cache
            ReportDetail("Validating cache...");
            _downloadService.ValidateAndCleanCache();

            // Identify actions needed
            LogInfo("----------------------------------------------------------------------");
            LogInfo("STATUS CHECKING");
            LogInfo("----------------------------------------------------------------------");
            var (toInstall, toUpdate, toUninstall, loopSuppressed) = IdentifyActions(manifestItems, catalogMap, itemFilterService);

            // Dictionary of items LoopGuard refused this run, keyed by lower-invariant
            // name. Surfaces in items.json as Warning + last_warning + status_reason_code,
            // and in a sibling reports/loop_suppressed.json for dashboards.
            var loopSuppressedByName = loopSuppressed.ToDictionary(
                x => x.Item.Name.ToLowerInvariant(),
                x => (x.Reason, x.Cause, x.InstalledVersion, x.WasUpdate, x.PendingRestart));

            // AutoRemove: queue uninstall for packages installed by Cimian but no longer in any manifest
            if (_manifestService.FetchFailed && (_config.AutoRemove || _config.UsageStaleUninstallEnabled))
            {
                LogInfo("A manifest could not be fetched - skipping automatic removals this run");
            }

            if (_config.AutoRemove && !_manifestService.FetchFailed)
            {
                var autoRemoveItems = IdentifyAutoRemoveItems(manifestItems, catalogMap);
                if (autoRemoveItems.Count > 0)
                {
                    ConsoleLogger.Info($"AutoRemove: {autoRemoveItems.Count} package(s) no longer in manifests");
                    foreach (var item in autoRemoveItems)
                    {
                        ConsoleLogger.Info($"    -> Auto-removing: {item.Name} v{item.Version}");
                        _sessionLogger?.Log("INFO", $"AutoRemove: {item.Name} v{item.Version} no longer in any manifest");
                    }
                    toUninstall.AddRange(autoRemoveItems);
                }
            }

            // Stale-usage removal: queue uninstall for opted-in packages whose
            // tracked executables nobody on the device has used within
            // unused_software_removal_info. Peer of AutoRemove, not a
            // dependency walker — and placed before the downstream filters so
            // install_window / blocking_applications / unattended gating apply
            // to these uninstalls the same as any other.
            if (_config.UsageStaleUninstallEnabled && !_manifestService.FetchFailed)
            {
                // Resolved here rather than in the constructor: preflight can
                // reload _config, and the source's lazy snapshot should reflect
                // this run's on-disk data, not engine-construction time.
                var usageSource = new ReportMateUsageDataSource();
                // Anything already queued this run — including a pending update for a
                // managed_updates item — defers stale evaluation to the next run.
                var queuedThisRun = toUninstall.Concat(toInstall).Concat(toUpdate).ToList();
                var staleUsageItems = await IdentifyStaleUsageItemsAsync(manifestItems, catalogMap, queuedThisRun, usageSource);
                if (staleUsageItems.Count > 0)
                {
                    ConsoleLogger.Info($"StaleUsage: {staleUsageItems.Count} package(s) untouched past their threshold");
                    toUninstall.AddRange(staleUsageItems);
                }
            }

            // Apply --item filter if specified (Go parity: pkg/filter)
            if (itemFilterService.HasFilter)
            {
                ConsoleLogger.Info($"Applying --item filter: [{string.Join(", ", itemFilterService.Items)}]");
                toInstall = itemFilterService.FilterCatalogItems(toInstall);
                toUpdate = itemFilterService.FilterCatalogItems(toUpdate);
                toUninstall = itemFilterService.FilterCatalogItems(toUninstall);

                // Log if everything was filtered out
                if (toInstall.Count == 0 && toUpdate.Count == 0 && toUninstall.Count == 0)
                {
                    ConsoleLogger.Warn("No pending actions match the --item filter");
                }

                // A self-serve click drives --item: the user explicitly asked for
                // these item(s). Any that produced no action are already in the
                // desired state, but with no signal the GUI navigates to Updates and
                // sits empty ("nothing happened"). Emit a terminal stage per
                // already-satisfied request so its row shows a confirming check
                // (Installed/Removed) instead of silence. Intent comes from the
                // manifest Action the self-serve merge set (install vs uninstall).
                // No-op without --show-status (no reporter).
                var actionedNames = new HashSet<string>(
                    toInstall.Concat(toUpdate).Concat(toUninstall).Select(c => c.Name),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var requested in itemFilterService.Items)
                {
                    if (actionedNames.Contains(requested)) continue;
                    var mi = manifestItems.FirstOrDefault(m =>
                        string.Equals(m.Name, requested, StringComparison.OrdinalIgnoreCase));
                    var alreadyRemoved = string.Equals(mi?.Action, "uninstall", StringComparison.OrdinalIgnoreCase);
                    ReportItemStatus(requested, alreadyRemoved ? "removed" : "installed");
                }
            }

            // Emit an early "pending" stage for every item this session will act on,
            // so the GUI shows a per-row spinner immediately — through dependency
            // resolution and downloads — instead of each row looking idle
            // ("Will be installed") until the install loop finally reaches it. The
            // per-item pending/downloading/installing/installed stages then update
            // each row in place. No-op when --show-status is off (no reporter).
            foreach (var ci in toInstall.Concat(toUpdate))
                ReportItemStatus(ci.Name, "pending");
            foreach (var ci in toUninstall)
                ReportItemStatus(ci.Name, "pending");

            // Resolve dependencies and update_for items (Go parity: process.go dependency resolution).
            // Walks both `requires` and `update_for` to the transitive closure so that a stale
            // dep gets surfaced even when its parent is already at the catalog version
            // (e.g. ManageUsersPrefs current, ManageUsers stale).
            ResolveDependencies(manifestItems, catalogMap, toUpdate, itemFilterService);

            // What goes with each removal, before anything is printed or deferred.
            PlanRemovals(manifestItems, catalogMap, toInstall, toUpdate, toUninstall);
            foreach (var ci in toUninstall)
                ReportItemStatus(ci.Name, "pending");
            foreach (var (name, why) in _removalRefusals)
                ReportItemStatus(name, "failed", why);

            // Print hierarchy and tables in checkonly mode (matches Go behavior - always shows this)
            if (_checkOnly)
            {
                // Go parity: When --item filter is active, display only filtered items
                // (Go filters manifestItems early via itemFilter.Apply)
                var displayItems = itemFilterService.HasFilter 
                    ? itemFilterService.FilterManifestItems(manifestItems) 
                    : manifestItems;
                    
                PrintCheckOnlyReport(displayItems, toInstall, toUpdate, toUninstall, catalogMap);
            }

            // Print summary
            PrintActionSummary(manifestItems, toInstall, toUpdate, toUninstall);

            // Mirror repo icons down for the MSC GUI so it renders real tiles
            // instead of generated solid-color fallbacks. Cosmetic: conditional
            // requests keep steady-state cost at one 304 per icon, and any
            // failure is logged and swallowed without affecting the run.
            using (var iconSync = new IconSyncService(_config))
            {
                await iconSync.SyncAsync(
                    manifestItems
                        .Where(mi => !string.IsNullOrEmpty(mi.Name))
                        .Select(mi =>
                        {
                            catalogMap.TryGetValue(mi.Name.ToLowerInvariant(), out var cat);
                            return (mi.Name, cat);
                        }),
                    cancellationToken);
            }

            // MSC branding / preferences from client_resources/{ClientIdentifier}.zip
            // (fallback site_default.zip). Cosmetic — same failure semantics as icons.
            await new ClientResourcesSyncService(_config).SyncAsync(cancellationToken);

            // Exit if check-only mode
            if (_checkOnly)
            {
                sessionStopwatch.Stop();
                LogInfo("----------------------------------------------------------------------");
                LogInfo("SESSION COMPLETE");
                LogInfo($"Total duration: {sessionStopwatch.Elapsed.TotalSeconds:F1}s");
                LogInfo("----------------------------------------------------------------------");
                LogInfo("Check-only mode - no actions performed");
                ReportStatus("Check complete");
                ReportPercent(100);
                
                // Collect items data for items.json report (Go parity: SetCurrentSessionPackagesInfo)
                // Check-only mode never runs installs/uninstalls, so no outcomes exist.
                CollectSessionItems(manifestItems, toInstall, toUpdate, toUninstall, catalogMap,
                    new Dictionary<string, ItemOutcome>(),
                    loopSuppressedByName);

                // Write InstallInfo.yaml for MSC GUI
                WriteInstallInfo(manifestItems, toInstall, toUpdate, toUninstall, catalogMap);

                // Postflight runs after a check too, as in Munki, so what the check found
                // reaches the reporting client now and not after the next install run.
                // Same order as an install run: reports on disk, postflight, end session.
                _sessionLogger?.GenerateReportsNow();
                await RunPostflightAfterReportsAsync(skipPostflight, cancellationToken);

                // End session for check-only
                EndSessionWithSummary("completed", toInstall.Count, toUpdate.Count, toUninstall.Count, 0, 0, manifestItems);
                return 0;
            }

            // Filter out items outside their install_window (applies to installs, updates, and uninstalls)
            // Exception: force_install_after_date overrides install_window — if deadline has passed, install anyway
            // Exception: a device that is provisioning ignores install_window until it converges
            var deferredItems = new List<CatalogItem>();
            var windowDeferredInstalls = new List<CatalogItem>();
            var now = DateTime.Now;
            var provisioning = ResolveProvisioningMode();
            var clientIdentifierAtStart = _config.ClientIdentifier;
            foreach (var list in new[] { toInstall, toUpdate, toUninstall })
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var item = list[i];
                    if (item.InstallWindow != null && !item.InstallWindow.IsWithinWindow(now))
                    {
                        // Deadline override: force_install_after_date takes priority over install_window
                        if (ForceDeadlineOverridesInstallWindow(item, now) && item.ForceInstallAfterDate is DateTime deadline)
                        {
                            LogInfo($"Installing {item.Name} v{item.Version} despite install_window {item.InstallWindow}: force_install_after_date {deadline:yyyy-MM-dd} has passed");
                            _sessionLogger?.LogStatusCheck(
                                item.Name, item.Version, "pending",
                                $"Deadline {deadline:yyyy-MM-dd} overrides install window {item.InstallWindow}",
                                Cimian.Core.Models.StatusReasonCode.DeadlineOverridesWindow,
                                Cimian.Core.Models.DetectionMethod.None, null, true);
                            continue; // Keep in list, don't defer
                        }

                        if (provisioning)
                        {
                            LogInfo($"Installing {item.Name} v{item.Version} outside install_window {item.InstallWindow}: device is provisioning");
                            _sessionLogger?.LogStatusCheck(
                                item.Name, item.Version, "pending",
                                $"Provisioning overrides install window {item.InstallWindow}",
                                Cimian.Core.Models.StatusReasonCode.ProvisioningOverridesWindow,
                                Cimian.Core.Models.DetectionMethod.None, null, true);
                            continue; // Keep in list, don't defer
                        }

                        LogInfo($"Deferred: {item.Name} v{item.Version} (outside install window {item.InstallWindow})");
                        _sessionLogger?.Log("INFO", $"Deferred {item.Name} v{item.Version}: outside install window {item.InstallWindow}");
                        _sessionLogger?.LogStatusCheck(
                            item.Name, item.Version, "deferred",
                            $"Outside install window {item.InstallWindow}",
                            Cimian.Core.Models.StatusReasonCode.DeferredInstallWindow,
                            Cimian.Core.Models.DetectionMethod.None, null, false);
                        RecordDeferral(item, list, toInstall, toUpdate,
                            $"Outside install window {item.InstallWindow}",
                            Cimian.Core.Models.StatusReasonCode.DeferredInstallWindow);
                        deferredItems.Add(item);
                        if (!ReferenceEquals(list, toUninstall)) windowDeferredInstalls.Add(item);
                        list.RemoveAt(i);
                    }
                }
            }
            if (deferredItems.Count > 0)
            {
                LogInfo($"{deferredItems.Count} item(s) deferred due to install_window restrictions");
            }

            // Per-item: defer items whose blocking_applications are running.
            // Installing while the blocking app is open would fail or destroy
            // the user's open work. Always applied — independent of mode/user.
            // Snapshot the running-process set once so the per-item check is O(1).
            var runningProcessNames = StatusService.GetRunningProcessNames();
            var blockedItems = new List<CatalogItem>();
            foreach (var list in new[] { toInstall, toUpdate, toUninstall })
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var item = list[i];
                    if (item.BlockingApps.Count == 0) continue;

                    if (StatusService.CheckBlockingApps(item.BlockingApps, runningProcessNames, out var running))
                    {
                        var runningList = string.Join(", ", running);
                        LogInfo($"Deferred: {item.Name} v{item.Version} (blocking applications running: {runningList})");
                        _sessionLogger?.Log("INFO", $"Deferred {item.Name} v{item.Version}: blocking applications running ({runningList})");
                        _sessionLogger?.LogStatusCheck(
                            item.Name, item.Version, "deferred",
                            $"Blocking applications running: {runningList}",
                            Cimian.Core.Models.StatusReasonCode.BlockingApps,
                            Cimian.Core.Models.DetectionMethod.None, null, true);
                        RecordDeferral(item, list, toInstall, toUpdate,
                            $"Blocking applications running: {runningList}",
                            Cimian.Core.Models.StatusReasonCode.BlockingApps);
                        blockedItems.Add(item);
                        list.RemoveAt(i);
                    }
                }
            }
            if (blockedItems.Count > 0)
            {
                LogInfo($"{blockedItems.Count} item(s) deferred while blocking applications are running");
            }

            DeferForDiskSpace(toInstall, toUpdate);

            // Auto mode + active user: restrict to items that can run silently
            // without disrupting the session. An item is eligible only if it is
            // marked unattended AND its restart_action would not reboot or log
            // the user out (Require* and Recommend* are both treated as
            // disruptive here). Everything else is deferred to a later run
            // (idle machine, interactive run, or scheduled maintenance window).
            var deferredForUser = new List<CatalogItem>();
            var inUse = _auto ? SessionSignOut.WhyInUse(new WtsUserSessions()) : null;
            if (inUse != null)
            {
                LogInfo($"User is active: {inUse} - restricting to unattended items that won't disrupt the session");
                _sessionLogger?.Log("INFO", "User is active - restricting auto run to unattended, non-disruptive items");

                foreach (var list in new[] { toInstall, toUpdate })
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var item = list[i];
                        string? deferReason = null;
                        if (!item.UnattendedInstall)
                        {
                            deferReason = "unattended_install is false";
                        }
                        else if (WouldInterruptUser(item))
                        {
                            deferReason = $"restart_action '{item.RestartAction}' would interrupt the active user";
                        }

                        if (deferReason != null)
                        {
                            LogInfo($"Deferred install of {item.Name} v{item.Version}: {deferReason}");
                            _sessionLogger?.Log("INFO", $"Deferred {item.Name} v{item.Version}: {deferReason} (auto mode, user active)");
                            _sessionLogger?.LogStatusCheck(
                                item.Name, item.Version, "deferred",
                                deferReason,
                                Cimian.Core.Models.StatusReasonCode.DeferredUserActive,
                                Cimian.Core.Models.DetectionMethod.None, null, true);
                            RecordDeferral(item, list, toInstall, toUpdate,
                                deferReason,
                                Cimian.Core.Models.StatusReasonCode.DeferredUserActive);
                            deferredForUser.Add(item);
                            list.RemoveAt(i);
                        }
                    }
                }

                for (int i = toUninstall.Count - 1; i >= 0; i--)
                {
                    var item = toUninstall[i];
                    string? deferReason = null;
                    if (!item.UnattendedUninstall)
                    {
                        deferReason = "unattended_uninstall is false";
                    }
                    else if (WouldInterruptUser(item, removal: true))
                    {
                        deferReason = $"restart_action '{item.EffectiveRestartAction(removal: true)}' would interrupt the active user";
                    }

                    if (deferReason != null)
                    {
                        LogInfo($"Deferred removal of {item.Name} v{item.Version}: {deferReason}");
                        _sessionLogger?.Log("INFO", $"Deferred removal of {item.Name} v{item.Version}: {deferReason} (auto mode, user active)");
                        _sessionLogger?.LogStatusCheck(
                            item.Name, item.Version, "deferred",
                            deferReason,
                            Cimian.Core.Models.StatusReasonCode.DeferredUserActive,
                            Cimian.Core.Models.DetectionMethod.None, null, true);
                        _deferredByName[item.Name] = ("uninstall", deferReason,
                            Cimian.Core.Models.StatusReasonCode.DeferredUserActive);
                        deferredForUser.Add(item);
                        toUninstall.RemoveAt(i);
                    }
                }

                if (deferredForUser.Count > 0)
                {
                    LogInfo($"{deferredForUser.Count} item(s) deferred while user is active");
                }
            }

            // After every deferral rule: what needs a deferred item waits with it.
            DeferDependentsOfDeferred(toInstall, toUpdate);
            DeferRemovalsWaitingOnDeferred(toUninstall);

            // Precache: download optional items marked with precache=true
            // This runs before installations so precached items are ready if the user requests them
            await PrecacheOptionalItemsAsync(manifestItems, catalogMap, cancellationToken);

            // Perform installations
            var installSuccess = true;
            var successCount = 0;
            var failCount = 0;
            var installOutcomes = new List<ItemOutcome>();
            var uninstallOutcomes = new List<ItemOutcome>();
            if (toInstall.Count > 0 || toUpdate.Count > 0)
            {
                var allToInstall = toInstall.Concat(toUpdate).ToList();
                
                // Go parity: Separate Cimian self-update packages from regular packages
                // Self-updates must be scheduled for next service restart, not installed directly
                // (because we can't update the running binary)
                var selfUpdateItems = new List<CatalogItem>();
                var regularItems = new List<CatalogItem>();
                
                foreach (var item in allToInstall)
                {
                    if (StatusService.IsCimianPackage(item))
                    {
                        selfUpdateItems.Add(item);
                        LogInfo($"Detected Cimian self-update package: {item.Name} v{item.Version}");
                        _sessionLogger?.Log("INFO", $"Detected Cimian self-update package: {item.Name} v{item.Version}");
                    }
                    else
                    {
                        regularItems.Add(item);
                    }
                }
                
                // Handle self-updates by scheduling them for next restart
                if (selfUpdateItems.Count > 0)
                {
                    LogInfo("═══════════════════════════════════════════════════════════════════════");
                    LogInfo("CIMIAN SELF-UPDATE DETECTED");
                    LogInfo($"   {selfUpdateItems.Count} self-update package(s) will be scheduled for next restart");
                    LogInfo("═══════════════════════════════════════════════════════════════════════");
                    _sessionLogger?.Log("INFO", $"Scheduling {selfUpdateItems.Count} self-update package(s) for next restart");
                    
                    foreach (var item in selfUpdateItems)
                    {
                        // Download the self-update package first
                        var downloads = await _downloadService.DownloadItemsAsync(new List<CatalogItem> { item }, null, cancellationToken);
                        downloads.TryGetValue(item.Name, out var localFile);
                        
                        if (string.IsNullOrEmpty(localFile))
                        {
                            ConsoleLogger.Error($"Failed to download self-update package: {item.Name}");
                            continue;
                        }
                        
                        // The self-update runs a .pkg through sbin-installer too.
                        if ((item.Installer.Type ?? "pkg").Equals("pkg", StringComparison.OrdinalIgnoreCase)
                            && !_installerService.CheckPkgSignature(item.Name, localFile).Allowed)
                        {
                            SelfUpdateService.DiscardRejected(localFile);
                            continue;
                        }

                        // Schedule the self-update for next service restart
                        var scheduled = SelfUpdateService.ScheduleSelfUpdate(
                            item.Name, 
                            item.Version, 
                            item.Installer.Type ?? "pkg", 
                            localFile);
                        
                        if (scheduled)
                        {
                            LogSuccess($"Self-update scheduled: {item.Name} v{item.Version}");
                            _sessionLogger?.Log("INFO", $"Self-update scheduled successfully: {item.Name} v{item.Version}");
                        }
                        else
                        {
                            ConsoleLogger.Error($"Failed to schedule self-update: {item.Name}");
                        }
                    }
                    
                    // Update allToInstall to only include regular items
                    allToInstall = regularItems;
                }
                
                // Install regular items (non-Cimian packages)
                if (allToInstall.Count > 0)
                {
                    ReportStatus("Installing updates...");
                    _sessionLogger?.Log("INFO", $"Installing {allToInstall.Count} items...");
                    installOutcomes = await PerformInstallationsAsync(allToInstall, cancellationToken);

                    // Per-item outcome counts (includes dependencies + update_for items)
                    successCount = installOutcomes.Count(o => o.Success);
                    failCount = installOutcomes.Count(o => !o.Success);
                    installSuccess = failCount == 0;
                }
                else if (selfUpdateItems.Count > 0)
                {
                    // Only self-updates were pending - they're scheduled, count as success
                    LogInfo("No regular packages to install. Self-updates will apply on next restart.");
                    _sessionLogger?.Log("INFO", "No regular packages to install. Self-updates will apply on next restart.");
                    successCount = selfUpdateItems.Count;
                }
            }

            // Perform uninstalls
            var uninstallSuccess = true;
            if (toUninstall.Count > 0)
            {
                _sessionLogger?.Log("INFO", $"Removing {toUninstall.Count} items...");
                uninstallOutcomes = await PerformUninstallsAsync(toUninstall, cancellationToken);
                uninstallSuccess = uninstallOutcomes.All(o => o.Success);

            }

            // Download what install_window held back, so the window is spent installing
            // rather than downloading. Runs after this session's own installs so it never
            // takes time from work that is due now.
            await PrecacheWindowDeferredItemsAsync(windowDeferredInstalls, cancellationToken);

            // Consume satisfied self-serve removal requests so they are not re-queued and
            // shown as pending every run (clean_up_managed_uninstalls). Refused ones and
            // ones with nothing to remove are dropped too, so this runs with no uninstalls.
            await CleanUpSelfServeUninstallsAsync(uninstallOutcomes);

            // Combine install + uninstall outcomes keyed by lower-invariant name so
            // CollectSessionItems can stamp each manifest item with its real result.
            var outcomesByName = new Dictionary<string, ItemOutcome>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in installOutcomes) outcomesByName[o.Name.ToLowerInvariant()] = o;
            foreach (var o in uninstallOutcomes) outcomesByName[o.Name.ToLowerInvariant()] = o;

            // Postflight deliberately does NOT run here. It used to, and postflight's
            // whole job is to hand this session's results to the reporting client -
            // but the results do not exist yet at this point. CollectSessionItems and
            // EndSessionWithSummary below are what write items.json, sessions.json and
            // events.json, so a postflight fired here collected the PREVIOUS session
            // every time. Measured on a render node: postflight ran at 07:45:29 and
            // items.json was not rewritten until 07:46:16, 47 seconds later, every
            // hour, for as long as the two have been scheduled together. The fleet
            // report was permanently one session behind the machine while last_seen
            // looked current, which is why devices showed failures they had already
            // recovered from. It now runs after the reports are on disk - see
            // RunPostflightAsync calls below.

            // Clear bootstrap mode if successful
            if (_isBootstrap && installSuccess && uninstallSuccess)
            {
                StatusService.DisableBootstrapMode();
            }

            // End provisioning mode once the device has converged on its final manifest.
            if (provisioning)
            {
                ClearProvisioningModeIfConverged(clientIdentifierAtStart, installSuccess && uninstallSuccess);
            }

            // Print final status
            sessionStopwatch.Stop();
            LogInfo("----------------------------------------------------------------------");
            LogInfo("SESSION COMPLETE");
            LogInfo($"Total duration: {sessionStopwatch.Elapsed.TotalSeconds:F1}s");
            LogInfo("----------------------------------------------------------------------");
            if (installSuccess && uninstallSuccess)
            {
                LogSuccess("All operations completed successfully");
                _sessionLogger?.Log("INFO", "All operations completed successfully");
                ReportStatus("Complete");
                ReportPercent(100);
                
                // Collect items data for items.json report
                CollectSessionItems(manifestItems, toInstall, toUpdate, toUninstall, catalogMap, outcomesByName, loopSuppressedByName);

                // Write InstallInfo.yaml for MSC GUI (post-install: actions completed)
                WriteInstallInfo(manifestItems, toInstall, toUpdate, toUninstall, catalogMap, outcomesByName.Values);

                // Put the reports on disk first, then hand them over, then end the
                // session. Postflight's whole purpose is to give the reporting client
                // this session's results, so it has to run after the reports exist -
                // and before EndSession, which closes the log files.
                _sessionLogger?.GenerateReportsNow();
                await RunPostflightAfterReportsAsync(skipPostflight, cancellationToken);

                EndSessionWithSummary("completed", toInstall.Count, toUpdate.Count, toUninstall.Count,
                    toInstall.Count + toUpdate.Count + toUninstall.Count, 0, manifestItems);

                // Handle restart_action: restart takes precedence over logout (Munki parity)
                if (_restartNeeded)
                {
                    PerformRestartAction();
                }
                else if (_logoutNeeded)
                {
                    PerformLogoutAction();
                }

                return 0;
            }
            else
            {
                ConsoleLogger.Warn("Some operations failed");
                ReportError("Some operations failed");

                // Collect items data for items.json report
                CollectSessionItems(manifestItems, toInstall, toUpdate, toUninstall, catalogMap, outcomesByName, loopSuppressedByName);

                // Write InstallInfo.yaml for MSC GUI (post-install: reflects final state)
                WriteInstallInfo(manifestItems, toInstall, toUpdate, toUninstall, catalogMap, outcomesByName.Values);

                // A partial failure is exactly the session a fleet report most needs.
                _sessionLogger?.GenerateReportsNow();
                await RunPostflightAfterReportsAsync(skipPostflight, cancellationToken);

                EndSessionWithSummary("partial_failure", toInstall.Count, toUpdate.Count, toUninstall.Count,
                    successCount, failCount, manifestItems);

                // Even on partial failure, honor restart/logout if any successful item required it
                if (_restartNeeded)
                {
                    PerformRestartAction();
                }
                else if (_logoutNeeded)
                {
                    PerformLogoutAction();
                }
                
                return 1;
            }
        }
        catch (Exception ex)
        {
            ReportError($"Update failed: {ex.Message}");
            ConsoleLogger.Error($"Update failed: {ex.Message}");
            if (_verbosity >= 2)
            {
                ConsoleLogger.Debug(ex.StackTrace ?? "");
            }

            await FinishFailedRunAsync(skipPostflight, cancellationToken);
            return 1;
        }
        finally
        {
            // Detach ConsoleLogger from SessionLogger before disposing
            ConsoleLogger.SetSessionLogger(null);
            // Always send quit and dispose resources
            _statusReporter?.Dispose();
            _sessionLogger?.Dispose();
        }
    }

    /// <summary>
    /// Ends a run that threw. As in Munki, postflight still runs, once, with the failure already
    /// in sessions.json and events.json so the reporting client sends it. A cancelled run is
    /// ended without it.
    /// </summary>
    internal async Task FinishFailedRunAsync(bool skipPostflight, CancellationToken cancellationToken)
    {
        var summary = new SessionLogSummary
        {
            TotalActions = 0,
            Failures = 1,
            PackagesHandled = new List<string>()
        };

        if (!_postflightStarted && !cancellationToken.IsCancellationRequested)
        {
            _sessionLogger?.RecordStatus("failed", summary);
            _sessionLogger?.GenerateReportsNow();
            await RunPostflightAfterReportsAsync(skipPostflight, cancellationToken);
        }

        _sessionLogger?.EndSession("failed", summary);
    }

    private bool _postflightStarted;

    /// <summary>For tests: what runs as the postflight script.</summary>
    internal Func<CancellationToken, Task<(bool Success, string Output)>>? PostflightRunner { get; set; }

    /// <summary>
    /// Runs the postflight script once the session's reports are on disk, so whatever it hands to
    /// the reporting client is this session's state. It must be called before the session ends,
    /// which closes the log files. A script that fails, times out or cannot be started is a warning
    /// and nothing more: it never changes the result of the run.
    /// </summary>
    internal async Task RunPostflightAfterReportsAsync(bool skipPostflight, CancellationToken cancellationToken)
    {
        if (skipPostflight || _config.NoPostflight) return;
        _postflightStarted = true;

        LogInfo("----------------------------------------------------------------------");
        LogInfo("POSTFLIGHT EXECUTION");
        LogInfo("----------------------------------------------------------------------");
        _sessionLogger?.Log("INFO", "Running postflight script...");
        try
        {
            var run = PostflightRunner ?? _scriptService.RunPostflightAsync;
            var (success, output) = await run(cancellationToken);
            if (!success)
            {
                ConsoleLogger.Warn($"Postflight script failed: {output}");
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Postflight script failed: {ex.Message}");
        }
    }

    // managed_updates items found absent this run, with the reason and reason code
    // recorded for each. managed_updates means "patch if present", so these are not
    // installed, not used as seeds of the dependency walk, and, as in Munki, left out
    // of items.json and InstallInfo.yaml.
    private readonly Dictionary<string, (string Reason, string ReasonCode)> _absentManagedUpdates = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyCollection<string> ManagedUpdatesSkippedAbsent => _absentManagedUpdates.Keys;

    /// <summary>Why each absent managed_updates item was skipped, as recorded in the status-check event.</summary>
    internal IReadOnlyDictionary<string, (string Reason, string ReasonCode)> ManagedUpdatesSkipReasons => _absentManagedUpdates;

    // Absent managed_updates items that another install or update requires (or that
    // are update_for one) and that are being installed for it. As in Munki 7, where
    // processInstall takes them up as dependencies after processManagedUpdate skipped
    // them, they are reported as installs: on managed_installs and processed_installs,
    // not on managed_updates.
    private readonly HashSet<string> _absentManagedUpdatesInstalledAsDependency = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Absent managed_updates items being installed as a dependency of another item.</summary>
    internal IReadOnlyCollection<string> ManagedUpdatesInstalledAsDependency => _absentManagedUpdatesInstalledAsDependency;

    /// <summary>
    /// The manifest action an item is reported under. An absent managed_updates item
    /// being installed as a dependency is reported as an install.
    /// </summary>
    private string ReportedAction(ManifestItem mi)
    {
        var action = mi.Action?.ToLowerInvariant() ?? "install";
        return action == "update" && _absentManagedUpdatesInstalledAsDependency.Contains(mi.Name)
            ? "install"
            : action;
    }

    // managed_updates items that are present but whose status check failed this run,
    // with the check's reason and reason code. Munki's installedState reads a failed
    // installcheck_script as installed, so it queues nothing for such an item; these
    // are likewise neither installed nor used as seeds of the dependency walk. Unlike
    // an absent item they are still reported, with the check's error.
    private readonly Dictionary<string, (string Reason, string ReasonCode)> _brokenCheckManagedUpdates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Present managed_updates items left alone because their status check failed.</summary>
    internal IReadOnlyDictionary<string, (string Reason, string ReasonCode)> ManagedUpdatesCheckFailures => _brokenCheckManagedUpdates;

    /// <summary>
    /// The reason and reason code recorded for a managed_updates item skipped as absent.
    /// When the check itself could not be evaluated, its own reason code is kept, so a
    /// broken check reads as broken rather than as a clean "not installed".
    /// </summary>
    internal static (string Reason, string ReasonCode, bool CheckFailed) DescribeAbsentManagedUpdate(
        Cimian.CLI.managedsoftwareupdate.Models.StatusCheckResult status, PresenceResult presence)
    {
        if (presence.FailureReasonCode != null)
            return ($"listed under managed_updates only; status check failed, so it is treated as not installed ({presence.Reason})",
                presence.FailureReasonCode, true);

        if (status.Status == "error")
            return ($"listed under managed_updates only; status check failed, so it is treated as not installed ({status.Reason})",
                string.IsNullOrEmpty(status.ReasonCode) ? Cimian.Core.Models.StatusReasonCode.CheckFailed : status.ReasonCode, true);

        return ($"listed under managed_updates only and not installed ({presence.Reason})",
            Cimian.Core.Models.StatusReasonCode.NotInstalled, false);
    }

    // Self Service requests for optional items with no version installed yet, and the
    // requires/update_for items pulled in only by such requests that have no version
    // installed either. As in Munki 7 (analyze.swift processInstall with
    // isOptionalInstall, which it passes on to requires and update_for items), the
    // deadline is not enforced for them: it neither overrides install_window nor goes
    // into their InstallInfo.yaml record. Once some version is installed it applies as
    // usual.
    private readonly HashSet<string> _deadlineWaivedOptionalInstalls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the item's force_install_after_date has passed and is enforced, so it is
    /// installed even outside its install_window.
    /// </summary>
    internal bool ForceDeadlineOverridesInstallWindow(CatalogItem item, DateTime now) =>
        item.ForceInstallAfterDate != null
        && now >= item.ForceInstallAfterDate.Value
        && !_deadlineWaivedOptionalInstalls.Contains(item.Name);

    /// <summary>
    /// Whether force_install_after_date is left unenforced for a manifest item: a Self
    /// Service request for an optional item with no version installed. Presence is
    /// Munki 7's someVersionInstalled.
    /// </summary>
    private bool IsDeadlineWaived(ManifestItem item, CatalogItem catalogItem, StatusCheckResult status) =>
        item.PromotedFromOptional
        && catalogItem.ForceInstallAfterDate != null
        && !_statusService.SomeVersionInstalled(catalogItem, status).Installed;

    internal (List<CatalogItem> ToInstall, List<CatalogItem> ToUpdate, List<CatalogItem> ToUninstall,
             List<(CatalogItem Item, string Reason, string? Cause, string? InstalledVersion, bool WasUpdate, bool PendingRestart)> LoopSuppressed)
        IdentifyActions(List<ManifestItem> manifestItems, Dictionary<string, CatalogItem> catalogMap,
                        ItemFilterService? itemFilterService = null)
    {
        var toInstall = new List<CatalogItem>();
        var toUpdate = new List<CatalogItem>();
        var toUninstall = new List<CatalogItem>();
        // Items LoopGuard refused this run. Tracked separately so CollectSessionItems
        // can stamp them as Warning instead of letting them fall through to "Installed".
        // PendingRestart entries are the benign flavor: a prior install just needs a
        // reboot to finalize — surfaced as Pending, not Warning.
        var loopSuppressed = new List<(CatalogItem, string, string?, string?, bool, bool)>();

        var sysArch = StatusService.GetSystemArchitecture();

        // Log manifest and catalog stats for debugging
        ConsoleLogger.Detail($"    IdentifyActions: {manifestItems.Count} manifest items, {catalogMap.Count} catalog items");

        foreach (var item in manifestItems)
        {
            if (string.IsNullOrEmpty(item.Name)) continue;

            // Go parity: pkg/filter applies the --item filter to manifestItems
            // BEFORE status checking, so a targeted run only status-checks the
            // named items (their dependency closure is resolved and checked
            // separately by ResolveDependencies). Skipping the rest here turns a
            // self-serve install from a full ~85-item CheckStatus sweep — the
            // "starting from scratch / taking forever" slowness — into a handful
            // of checks. Non-targeted managed items default to "Installed" in the
            // session report (SessionItemStatusResolver), which is what they were.
            if (itemFilterService?.HasFilter == true
                && !itemFilterService.Items.Contains(item.Name))
            {
                continue;
            }

            var key = item.Name.ToLowerInvariant();
            
            if (!catalogMap.TryGetValue(key, out var catalogItem))
            {
                // A failed manifest may name the catalog that has it, so the request waits.
                if (item.IsSelfServeRemoval && !_manifestService.FetchFailed)
                {
                    DecideSelfServeRemoval(null, () => false, out var notInCatalog);
                    RecordSelfServeRemoval(item.Name, notInCatalog);
                }
                // Go behavior: items not in catalog with action=install are new installs
                // But we need the catalog item for installation - log this discrepancy
                ConsoleLogger.Detail($"    Item not in catalog: {item.Name} (action: {item.Action})");
                continue;
            }

            // Check architecture compatibility
            if (!CatalogService.SupportsArchitecture(catalogItem, sysArch))
            {
                ConsoleLogger.Info($"Skipping {item.Name}: architecture mismatch (system: {sysArch}, item version: {catalogItem.Version}, item arch: [{string.Join(",", catalogItem.SupportedArch)}])");
                continue;
            }

            switch (item.Action.ToLowerInvariant())
            {
                case "install":
                case "update":
                    // Gate install-like actions on OS-version and agent-version eligibility.
                    // Uninstall is intentionally excluded so an item that becomes unsupported
                    // on the current OS or requires a newer agent can still be removed.
                    // default_installs are NOT handled here: they seed SelfServe once
                    // (ManifestService.SeedDefaultInstallsAsync) and then install via the
                    // SelfServe-promoted "install" action. Leftover Action=default is a no-op.
                    if (!IsEligibleForOsVersion(catalogItem, out var osReason, out var osReasonCode))
                    {
                        ConsoleLogger.Info($"Skipping {item.Name}: {osReason}");
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name,
                            catalogItem.Version,
                            "skipped",
                            osReason,
                            osReasonCode,
                            DetectionMethod.None,
                            null,
                            false);
                        break;
                    }

                    if (!IsEligibleForAgentVersion(catalogItem, out var agentSkipReason, out var agentSkipCode))
                    {
                        ConsoleLogger.Info($"Skipping {item.Name}: {agentSkipReason}");
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name,
                            catalogItem.Version,
                            "skipped",
                            agentSkipReason,
                            agentSkipCode,
                            DetectionMethod.None,
                            null,
                            false);
                        break;
                    }

                    if (!MeetsInstallableCondition(catalogItem, out var conditionReason, out var conditionCode))
                    {
                        ConsoleLogger.Info($"Skipping {item.Name}: {conditionReason}");
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name,
                            catalogItem.Version,
                            "skipped",
                            conditionReason,
                            conditionCode,
                            DetectionMethod.None,
                            null,
                            false);
                        break;
                    }

                    // Go treats both install and update actions the same - calls CheckStatus
                    var status = _statusService.CheckStatus(catalogItem, item.Action.ToLowerInvariant(), _config.CachePath);
                    ConsoleLogger.Detail($"    CheckStatus for {item.Name}: NeedsAction={status.NeedsAction}, IsUpdate={status.IsUpdate}, Status={status.Status}, Reason={status.Reason}, ReasonCode={status.ReasonCode}");

                    // managed_updates only patches what is already there. An item listed
                    // only under it (an entry also under managed_installs deduplicates to
                    // "install") is left alone on a machine that does not have it.
                    // Presence is Munki 7's someVersionInstalled, as analyze.swift
                    // processManagedUpdate uses it, not the status check.
                    // A failed check is looked at even when it asks for no action (an
                    // installcheck_script timeout does), so it is reported as failed.
                    if ((status.NeedsAction || status.Status == "error")
                        && item.Action.Equals("update", StringComparison.OrdinalIgnoreCase))
                    {
                        var presence = _statusService.SomeVersionInstalled(catalogItem, status);
                        if (!presence.Installed)
                        {
                            var (absentReason, absentReasonCode, checkFailed) = DescribeAbsentManagedUpdate(status, presence);
                            // A clean absence is routine (Munki logs it with display.debug1);
                            // a check that could not run is not.
                            if (checkFailed)
                                ConsoleLogger.Warn($"Skipping {item.Name}: {absentReason}");
                            else
                                ConsoleLogger.Detail($"Skipping {item.Name}: {absentReason}");
                            _sessionLogger?.LogStatusCheck(
                                catalogItem.Name,
                                catalogItem.Version,
                                "skipped",
                                absentReason,
                                absentReasonCode,
                                status.DetectionMethod,
                                null,
                                false);
                            _absentManagedUpdates[catalogItem.Name] = (absentReason, absentReasonCode);
                            break;
                        }

                        // Present, but the status check itself failed, so there is no
                        // telling what needs doing. Munki queues nothing here; a fresh
                        // install would replace whatever is on the machine on a guess.
                        if (status.Status == "error")
                        {
                            var checkReasonCode = string.IsNullOrEmpty(status.ReasonCode)
                                ? Cimian.Core.Models.StatusReasonCode.CheckFailed
                                : status.ReasonCode;
                            ConsoleLogger.Warn($"Leaving {item.Name} alone: listed under managed_updates and installed, but its status check failed ({status.Reason})");
                            _sessionLogger?.LogStatusCheck(
                                catalogItem.Name,
                                catalogItem.Version,
                                status.Status,
                                status.Reason,
                                checkReasonCode,
                                status.DetectionMethod,
                                status.InstalledVersion,
                                false);
                            _brokenCheckManagedUpdates[catalogItem.Name] = (status.Reason, checkReasonCode);
                            break;
                        }
                    }

                    // Log status check event with full reason tracking
                    _sessionLogger?.LogStatusCheck(
                        catalogItem.Name,
                        catalogItem.Version,
                        status.Status,
                        status.Reason,
                        status.ReasonCode,
                        status.DetectionMethod,
                        status.InstalledVersion,
                        status.NeedsAction);

                    // Keep what detection found. This is the only point in the run that
                    // holds it, and the session report is built long after the check.
                    RememberStatus(catalogItem.Name, status);

                    if (!status.NeedsAction)
                    {
                        // The item's own checks are satisfied: whatever a previous run was
                        // looping on is resolved. Retire the loop history now rather than
                        // waiting out the window — a converged package is a fixed package,
                        // and a window left open keeps it reported as broken (and floors
                        // its next window) for up to LoopMaxTime after the fact.
                        _loopGuard?.NoteConverged(catalogItem.Name, ComputeCatalogFingerprint(catalogItem));
                    }

                    if (status.NeedsAction)
                    {
                        // Remember WHY this item needs to run. LoopGuard replays it in the
                        // suppression warning, so a loop reports the failing criterion
                        // (path, product code, script output) instead of only the counting
                        // rule that tripped.
                        RememberInstallTrigger(catalogItem.Name, status);

                        // --item targets specific packages by name; bypass LoopGuard for those
                        // (run-scoped only — persistent suppression state is left intact so
                        // future runs without --item still honor it).
                        // OnDemand items also bypass: by design they (re)install every run, so
                        // the loop guard would otherwise suppress legitimate repeat installs.
                        // Recurring items bypass for the same reason: idempotent maintenance
                        // scripts (cache clears, time sync, account checks) are meant to run
                        // every session, so their repeated same-version runs are not a loop.
                        var bypassLoopGuard = catalogItem.OnDemand
                            || catalogItem.Recurring
                            || (itemFilterService != null
                                && itemFilterService.HasFilter
                                && itemFilterService.Items.Contains(catalogItem.Name));

                        if (bypassLoopGuard)
                        {
                            var bypassReason = catalogItem.OnDemand ? "OnDemand"
                                : catalogItem.Recurring ? "recurring" : "--item";
                            var msg = $"{bypassReason}: bypassing LoopGuard for '{catalogItem.Name}'";
                            ConsoleLogger.Info(msg);
                        }

                        // Check LoopGuard before adding to install list
                        if (_loopGuard != null && !bypassLoopGuard)
                        {
                            var fingerprint = ComputeCatalogFingerprint(catalogItem);

                            // A prior successful install may be awaiting a reboot to
                            // finalize (restart_action items whose installcheck can't
                            // pass until the machine restarts). Defer instead of
                            // reinstalling every session until the reboot happens.
                            var (defer, deferReason) = _loopGuard.ShouldDeferForRestart(catalogItem.Name, fingerprint);
                            if (defer)
                            {
                                ConsoleLogger.Info(deferReason);
                                _sessionLogger?.LogStatusCheck(
                                    catalogItem.Name,
                                    catalogItem.Version,
                                    "deferred",
                                    deferReason,
                                    Cimian.Core.Models.StatusReasonCode.PendingReboot,
                                    Cimian.Core.Models.DetectionMethod.None,
                                    status.InstalledVersion,
                                    false);
                                loopSuppressed.Add((catalogItem, deferReason, null, status.InstalledVersion, status.IsUpdate, true));
                                break; // Skip this item
                            }

                            var (suppress, loopReason) = _loopGuard.ShouldSuppress(
                                catalogItem.Name, catalogItem.Version, fingerprint, TriggerFrom(status));
                            if (suppress)
                            {
                                // Two messages, not one paragraph: what the loop is, and
                                // what the package's checks keep finding.
                                var loopCause = _loopGuard.GetSuppressionCause(catalogItem.Name);
                                ConsoleLogger.Warn(loopReason);
                                if (!string.IsNullOrEmpty(loopCause))
                                {
                                    ConsoleLogger.Warn(loopCause);
                                }
                                _sessionLogger?.LogStatusCheck(
                                    catalogItem.Name,
                                    catalogItem.Version,
                                    "suppressed",
                                    loopReason,
                                    Cimian.Core.Models.StatusReasonCode.LoopSuppressed,
                                    Cimian.Core.Models.DetectionMethod.None,
                                    status.InstalledVersion,
                                    false);
                                loopSuppressed.Add((catalogItem, loopReason, loopCause, status.InstalledVersion, status.IsUpdate, false));
                                break; // Skip this item
                            }
                        }

                        if (IsDeadlineWaived(item, catalogItem, status))
                        {
                            _deadlineWaivedOptionalInstalls.Add(catalogItem.Name);
                            ConsoleLogger.Detail($"    force_install_after_date not enforced for {item.Name}: optional install requested in Self Service, no version installed yet");
                        }

                        if (status.IsUpdate)
                        {
                            toUpdate.Add(catalogItem);
                            ConsoleLogger.Info($"    -> Adding to toUpdate");
                        }
                        else
                        {
                            toInstall.Add(catalogItem);
                            ConsoleLogger.Info($"    -> Adding to toInstall");
                        }
                    }
                    break;

                case "default":
                    // Manifest default_installs only seed SelfServe; they do not force
                    // install. After SeedDefaultInstallsAsync + MergeSelfServe, the
                    // winning action is SelfServe "install". A leftover Action=default
                    // (missing optional_installs, or local-only manifest without seed)
                    // is intentionally skipped.
                    ConsoleLogger.Detail($"    Skipping default_installs marker item: {item.Name} (installs only via SelfServe seed)");
                    break;

                case "optional":
                    // Munki parity: force_install_after_date does not apply to a title that is
                    // only in optional_installs. The user must opt in (SelfServe promotes the
                    // action to install) before a deadline can queue or banner the item.
                    break;

                case "uninstall":
                    if (item.IsSelfServeRemoval)
                    {
                        // Munki 7 processRemoval: in the catalog, removable, and installed.
                        var decision = DecideSelfServeRemoval(catalogItem,
                            () => CheckRemovalStatus(catalogItem!).NeedsAction,
                            out var selfServeReason);
                        if (decision == SelfServeRemovalDecision.Remove)
                        {
                            toUninstall.Add(catalogItem);
                        }
                        else
                        {
                            RecordSelfServeRemoval(item.Name, selfServeReason);
                        }
                        break;
                    }

                    if (catalogItem.IsUninstallable())
                    {
                        // Check before removing: an item that is already gone would
                        // otherwise run its uninstaller and postuninstall_script every run.
                        var removalStatus = CheckRemovalStatus(catalogItem);
                        ConsoleLogger.Detail($"    CheckUninstallStatus for {item.Name}: NeedsAction={removalStatus.NeedsAction}, Status={removalStatus.Status}, Reason={removalStatus.Reason}");
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name, catalogItem.Version, removalStatus.Status,
                            removalStatus.Reason, removalStatus.ReasonCode, removalStatus.DetectionMethod,
                            removalStatus.InstalledVersion, removalStatus.NeedsAction);

                        if (removalStatus.NeedsAction)
                        {
                            toUninstall.Add(catalogItem);
                        }
                    }
                    break;

                case "profile":
                case "app":
                    // External MDM management - skip
                    ConsoleLogger.Detail($"    Skipping external item: {item.Name} (action: {item.Action})");
                    break;
            }
        }

        return (toInstall, toUpdate, toUninstall, loopSuppressed);
    }

    /// <summary>
    /// Identifies packages installed by Cimian (in ManagedInstalls registry) that are no longer
    /// referenced in any manifest. These are candidates for automatic removal.
    /// </summary>
    private List<CatalogItem> IdentifyAutoRemoveItems(
        List<ManifestItem> manifestItems, Dictionary<string, CatalogItem> catalogMap)
    {
        var autoRemove = new List<CatalogItem>();

        var manifestedNames = new HashSet<string>(
            manifestItems.Select(m => m.Name).Where(n => !string.IsNullOrEmpty(n)),
            StringComparer.OrdinalIgnoreCase);

        try
        {
            using var managedKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\ManagedInstalls");
            if (managedKey == null) return autoRemove;

            foreach (var name in managedKey.GetSubKeyNames())
            {
                if (manifestedNames.Contains(name)) continue;

                using var itemKey = managedKey.OpenSubKey(name);
                var version = itemKey?.GetValue("Version")?.ToString() ?? "0";

                if (catalogMap.TryGetValue(name.ToLowerInvariant(), out var catalogItem))
                {
                    if (catalogItem.IsUninstallable())
                    {
                        autoRemove.Add(catalogItem);
                    }
                    else
                    {
                        ConsoleLogger.Detail($"    AutoRemove: skipping {name} (not uninstallable)");
                    }
                }
                else
                {
                    ConsoleLogger.Detail($"    AutoRemove: skipping {name} (not in catalog)");
                }
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"AutoRemove: failed to enumerate ManagedInstalls registry: {ex.Message}");
        }

        return autoRemove;
    }

    /// <summary>
    /// Identifies Cimian-installed packages eligible for stale-usage removal:
    /// opted in via unused_software_removal_info, unattended-uninstallable,
    /// and untouched by every user on the device past the threshold per the
    /// usage data source. Candidates come from the ManagedInstalls registry,
    /// scoped per <see cref="StaleUsageEvaluator.ClassifyScope"/>:
    /// admin-manifested items are never touched; self-serve installs get their
    /// subscription cleared (so the removal sticks and the item stays offered
    /// in MSC), and unsubscribed optional items and orphans uninstall directly.
    /// </summary>
    private async Task<List<CatalogItem>> IdentifyStaleUsageItemsAsync(
        List<ManifestItem> manifestItems,
        Dictionary<string, CatalogItem> catalogMap,
        List<CatalogItem> alreadyQueued,
        IUsageDataSource usageSource)
    {
        var stale = new List<CatalogItem>();

        if (!usageSource.IsAvailable)
        {
            ConsoleLogger.Info($"StaleUsage: usage source '{usageSource.SourceName}' unavailable - skipping pass");
            return stale;
        }

        var freshness = usageSource.GetDataFreshnessDays();
        if (freshness > _config.UsageStaleUninstallMaxSourceStalenessDays)
        {
            ConsoleLogger.Warn(
                $"StaleUsage: usage data is {freshness} day(s) old (max {_config.UsageStaleUninstallMaxSourceStalenessDays}) - skipping pass");
            return stale;
        }

        // manifestItems is already deduplicated, so one entry per name carries
        // the winning action (and the IsSelfServe flag from the merge).
        var manifestByName = new Dictionary<string, ManifestItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var mi in manifestItems)
        {
            if (!string.IsNullOrEmpty(mi.Name)) manifestByName.TryAdd(mi.Name, mi);
        }
        var queuedNames = new HashSet<string>(
            alreadyQueued.Select(i => i.Name),
            StringComparer.OrdinalIgnoreCase);

        // One service for the whole pass: its YAML serializers and file lock are
        // instance-scoped, so reusing a single instance both avoids rebuilding
        // that state per item and keeps every subscription mutation behind one
        // semaphore. Only constructed when the pass actually has work to do.
        SelfServiceManifestService? selfServiceManifest = null;

        try
        {
            using var managedKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\ManagedInstalls");
            if (managedKey == null) return stale;

            foreach (var name in managedKey.GetSubKeyNames())
            {
                if (queuedNames.Contains(name)) continue;

                var scope = StaleUsageEvaluator.ClassifyScope(manifestByName.GetValueOrDefault(name));
                if (scope == StaleUsageScope.Protected) continue;

                if (!catalogMap.TryGetValue(name.ToLowerInvariant(), out var catalogItem)) continue;

                var decision = StaleUsageEvaluator.Evaluate(
                    catalogItem, usageSource, _config.UsageStaleUninstallMinimumHistoryDays);

                switch (decision.Outcome)
                {
                    case StaleUsageOutcome.Stale:
                        ConsoleLogger.Info(
                            $"    -> StaleUsage: {catalogItem.Name} ({scope}) untouched {decision.DaysSinceLastUsed:F0} day(s) (threshold {decision.ThresholdDays}) - queuing uninstall");
                        // "pending" (not a custom status) so NormalizeItemStatus maps it
                        // for downstream consumers; the reason code marks it a removal.
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name, catalogItem.Version, "pending",
                            $"untouched {decision.DaysSinceLastUsed:F0} day(s), threshold {decision.ThresholdDays}, source {usageSource.SourceName}, scope {scope}",
                            StatusReasonCode.StaleUsageUninstall,
                            DetectionMethod.ReportMateUsage,
                            needsAction: true);

                        // Self-serve and optional items must also drop any self-serve
                        // subscription — same effect as the user clicking Remove in
                        // MSC — or the next run's merge would reinstall the item.
                        // ManagedUpdate items only get lingering install requests
                        // cleared (no removal request: the admin's update policy
                        // would veto-log it every run). Check-only must not mutate
                        // state, so only report there.
                        if (scope != StaleUsageScope.Orphan)
                        {
                            if (_checkOnly)
                            {
                                ConsoleLogger.Info($"    StaleUsage: would clear self-serve subscription for {catalogItem.Name} (check-only)");
                            }
                            else if (scope == StaleUsageScope.ManagedUpdate)
                            {
                                selfServiceManifest ??= new SelfServiceManifestService();
                                await selfServiceManifest.RemoveRequestAsync(catalogItem.Name);
                            }
                            else
                            {
                                selfServiceManifest ??= new SelfServiceManifestService();
                                await selfServiceManifest.AddRemovalRequestAsync(catalogItem.Name);
                                ConsoleLogger.Info($"    StaleUsage: cleared self-serve subscription for {catalogItem.Name} (still available in MSC)");
                            }
                        }
                        stale.Add(catalogItem);
                        break;

                    case StaleUsageOutcome.NoUsageData:
                        ConsoleLogger.Detail($"    StaleUsage: {catalogItem.Name} has no usage data - skipping (fail-safe)");
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name, catalogItem.Version, "installed",
                            "stale-usage check skipped: no usage data for any tracked executable",
                            StatusReasonCode.StaleUsageSkippedNoData,
                            DetectionMethod.ReportMateUsage);
                        break;

                    case StaleUsageOutcome.InsufficientHistory:
                        ConsoleLogger.Detail($"    StaleUsage: {catalogItem.Name} - insufficient usage history on device - skipping");
                        _sessionLogger?.LogStatusCheck(
                            catalogItem.Name, catalogItem.Version, "installed",
                            $"stale-usage check skipped: device history {usageSource.GetHistoryDays()} day(s) below minimum",
                            StatusReasonCode.StaleUsageSkippedInsufficientHistory,
                            DetectionMethod.ReportMateUsage);
                        break;

                    case StaleUsageOutcome.RecentlyUsed:
                        ConsoleLogger.Detail(
                            $"    StaleUsage: {catalogItem.Name} used {decision.DaysSinceLastUsed:F0} day(s) ago (threshold {decision.ThresholdDays}) - keeping");
                        break;

                    case StaleUsageOutcome.NotUnattended:
                    case StaleUsageOutcome.NotUninstallable:
                    case StaleUsageOutcome.NoTrackedExecutables:
                        ConsoleLogger.Detail($"    StaleUsage: {catalogItem.Name} skipped ({decision.Outcome})");
                        break;

                    // NotOptedIn is the overwhelmingly common case - stay silent.
                }
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"StaleUsage: failed to enumerate ManagedInstalls registry: {ex.Message}");
        }

        return stale;
    }

    /// <summary>
    /// Expands the manifest's install/update list along both <c>requires</c> and
    /// <c>update_for</c> to the transitive closure, status-checks every dep, and
    /// promotes anything that needs action into the toUpdate list.
    /// </summary>
    /// <remarks>
    /// Runs in both checkonly and real install paths (called before the checkonly
    /// exit). Replaces the prior one-shot <c>update_for</c>-only walk, which
    /// missed two cases:
    ///   1. A stale <c>requires:</c> dep when the parent is already at the catalog
    ///      version (e.g. ManageUsersPrefs current, ManageUsers stale) — the prior
    ///      code only ran requires-resolution from inside the install path, which
    ///      is unreachable when the parent's CheckStatus returns NeedsAction=False.
    ///   2. Chained <c>update_for</c> beyond depth 1, because the prior code only
    ///      iterated the original manifest list, not the deps it added.
    /// The closure walk lives in <see cref="CatalogService.BuildDependencyClosure"/>;
    /// this method does the I/O (status check, manifest mutation).
    /// </remarks>
    internal void ResolveDependencies(
        List<ManifestItem> manifestItems,
        Dictionary<string, CatalogItem> catalogMap,
        List<CatalogItem> itemsToProcess,
        ItemFilterService? itemFilterService = null)
    {
        LogInfo("Resolving dependencies (requires and update_for)...");

        var existingNames = new HashSet<string>(
            manifestItems.Select(m => m.Name.ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        // Map name → set of actions already declared by the manifest, so we can
        // detect deps that conflict with explicit uninstall/profile/app entries.
        // A single name may appear in multiple manifest items (e.g. install +
        // uninstall in different inputs); the explicit non-install action wins.
        var manifestActions = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mi in manifestItems)
        {
            var action = mi.Action?.ToLowerInvariant();
            if (string.IsNullOrEmpty(action)) continue;
            if (!manifestActions.TryGetValue(mi.Name, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                manifestActions[mi.Name] = set;
            }
            set.Add(action);
        }

        // Seeds: every manifest item whose intent is install/update. Action comes
        // from manifest intent (managed_installs/managed_updates), not current
        // install state, so up-to-date items are still walked for stale deps.
        // On a targeted (--item) run, only seed the dependency walk from the
        // named items. Otherwise ResolveDependencies would rebuild the full
        // closure from every install/update manifest item and CheckStatus each
        // one — re-introducing the very sweep the IdentifyActions filter skips.
        var seedNames = manifestItems
            .Where(m => m.Action?.ToLowerInvariant() == "install" || m.Action?.ToLowerInvariant() == "update")
            // A managed_updates item that is not installed was skipped, so nothing
            // is installed on its behalf either.
            .Where(m => !_absentManagedUpdates.ContainsKey(m.Name))
            .Where(m => !_brokenCheckManagedUpdates.ContainsKey(m.Name))
            .Where(m => itemFilterService?.HasFilter != true || itemFilterService.Items.Contains(m.Name))
            .Select(m => m.Name)
            .ToList();

        LogDetail($"    Resolving deps for {seedNames.Count} manifest item(s)");

        var deps = CatalogService.BuildDependencyClosure(seedNames, catalogMap);

        // Munki 7 processes managed_installs and managed_updates before Self Service
        // requests, so a dependency reachable from any managed seed is processed as a
        // managed item and keeps its deadline. Only one reached through Self Service
        // requests alone is processed as an optional install.
        var promotedSeeds = manifestItems
            .Where(m => m.PromotedFromOptional)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var managedSeeds = seedNames.Where(n => !promotedSeeds.Contains(n)).ToList();
        var managedReach = new HashSet<string>(
            managedSeeds.Concat(CatalogService.BuildDependencyClosure(managedSeeds, catalogMap)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var depName in deps)
        {
            var depKey = depName.ToLowerInvariant();
            if (!catalogMap.TryGetValue(depKey, out var depItem))
            {
                LogDetail($"    Skipping {depName} - not found in catalog");
                continue;
            }

            // Skip deps that the manifest has already claimed with a conflicting
            // action: explicit uninstall must not be reversed by a transitive
            // install; MDM-managed profile/app items are handled externally.
            if (manifestActions.TryGetValue(depItem.Name, out var actions)
                && (actions.Contains("uninstall") || actions.Contains("profile") || actions.Contains("app")))
            {
                LogInfo($"Skipping dependency {depItem.Name}: manifest action [{string.Join(",", actions)}] takes precedence");
                continue;
            }

            // Left out of the run, not planned and then skipped, so it is not shown as pending.
            if (!MeetsInstallableCondition(depItem, out var conditionReason, out _))
            {
                LogInfo($"Skipping dependency {depItem.Name}: {conditionReason}");
                continue;
            }

            // A present managed_updates item whose status check failed is left alone
            // here too. Munki 7's installedState reads the failed check as installed
            // whenever the item is processed, as a dependency as well, so nothing is
            // installed for it. It stays reported with the check's error.
            if (_brokenCheckManagedUpdates.ContainsKey(depItem.Name))
            {
                LogInfo($"Skipping dependency {depItem.Name}: listed under managed_updates and installed, but its status check failed");
                continue;
            }

            var status = _statusService.CheckStatus(depItem, "install", _config.CachePath);

            LogInfo($"Dependency {depItem.Name} v{depItem.Version}: needsAction={status.NeedsAction} ({status.Reason})");

            if (status.NeedsAction
                && depItem.ForceInstallAfterDate != null
                && !managedReach.Contains(depItem.Name)
                && !_statusService.SomeVersionInstalled(depItem, status).Installed)
            {
                _deadlineWaivedOptionalInstalls.Add(depItem.Name);
                LogDetail($"    force_install_after_date not enforced for {depItem.Name}: required by an optional install requested in Self Service, no version installed yet");
            }

            // Dependencies reach items.json too, so their detection result matters here.
            RememberStatus(depItem.Name, status);

            if (!existingNames.Contains(depKey))
            {
                manifestItems.Add(new ManifestItem
                {
                    Name = depItem.Name,
                    Action = "install",
                    SourceManifest = "dependency"
                });
                existingNames.Add(depKey);
            }

            if (status.NeedsAction
                && !itemsToProcess.Any(i => i.Name.Equals(depItem.Name, StringComparison.OrdinalIgnoreCase)))
            {
                itemsToProcess.Add(depItem);
            }

            if (status.NeedsAction && _absentManagedUpdates.ContainsKey(depItem.Name))
            {
                _absentManagedUpdatesInstalledAsDependency.Add(depItem.Name);
                LogInfo($"Dependency {depItem.Name} is listed under managed_updates and not installed; installing it for the item that needs it");
            }
        }

        var depCount = manifestItems.Count(m => m.SourceManifest == "dependency");
        // Go parity: Count only managed items (exclude profile/app which are MDM-managed)
        var managedCount = manifestItems.Count(m =>
        {
            var action = m.Action?.ToLowerInvariant();
            return action != "profile" && action != "app";
        });
        if (depCount > 0)
        {
            LogInfo($"Dependency resolution complete: {depCount} dependency item(s) tracked");
            LogInfo($"Added dependencies: {string.Join(", ", manifestItems.Where(m => m.SourceManifest == "dependency").Select(m => m.Name))}");
        }
        LogInfo($"Managed items: {managedCount} (excludes {manifestItems.Count - managedCount} MDM profiles/apps)");
    }

    private void PrintActionSummary(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall)
    {
        var total = toInstall.Count + toUpdate.Count + toUninstall.Count;

        if (total == 0)
        {
            Log();
            Log("All software is up to date");
            Log();
            return;
        }

        Log();
        Log("SUMMARY");
        // Go parity: Exclude profile/app actions - these are MDM-managed externally (managed_profiles, managed_apps)
        var managedItems = manifestItems.Where(m => 
        {
            var action = m.Action?.ToLowerInvariant();
            return action != "profile" && action != "app";
        }).ToList();
        
        var installCount = managedItems.Count(m => m.Action?.ToLowerInvariant() == "install");
        var updateCount = managedItems.Count(m => m.Action?.ToLowerInvariant() == "update");
        var uninstallCount = managedItems.Count(m => m.Action?.ToLowerInvariant() == "uninstall");
        Log($"   Total managed items: {managedItems.Count} ({installCount} installs, {updateCount} updates, {uninstallCount} removals)");
        Log($"   Pending actions: {total} ({toInstall.Count} installs, {toUpdate.Count} updates, {toUninstall.Count} removals)");
        Log();
    }

    private async Task<List<ItemOutcome>> PerformInstallationsAsync(
        List<CatalogItem> items,
        CancellationToken cancellationToken)
    {
        LogInfo($"Installing/updating {items.Count} items with dependency processing...");

        // A requirement must be installed before the item that requires it, but
        // the list arrives as installs then updates, in manifest and discovery order.
        items = CatalogService.OrderByRequires(items, _catalogMap);

        var outcomes = new List<ItemOutcome>();
        var successCount = 0;
        var failCount = 0;
        var totalItems = items.Count;

        // Download all items first (including potential dependencies)
        // Note: Dependencies not in this list will be downloaded on-demand during processing
        LogInfo("----------------------------------------------------------------------");
        LogInfo("DOWNLOADING PACKAGES");
        LogInfo("----------------------------------------------------------------------");
        ReportStatus("Downloading...");
        ReportDetail($"Downloading {items.Count} items...");
        LogInfo($"Downloading {items.Count} items...");

        // Seed every row in the GUI before work starts.
        foreach (var item in items)
        {
            ReportItemStatus(item.Name, "pending");
        }

        var downloadCount = 0;
        var downloadProgress = new Progress<(string ItemName, double Percent)>(p =>
        {
            // Report which item is being downloaded with version info
            var matchingItem = items.FirstOrDefault(i => i.Name == p.ItemName);
            var version = matchingItem?.Version;
            var label = !string.IsNullOrEmpty(version) ? $"{p.ItemName} {version}" : p.ItemName;

            if (p.Percent <= 0)
            {
                // Starting a new item download
                downloadCount++;
                ReportItemStatus(p.ItemName, "downloading");
                ReportDetail($"Downloading {label} ({downloadCount}/{items.Count})");
            }
        });
        var downloadedPaths = await _downloadService.DownloadItemsAsync(items, downloadProgress, cancellationToken);

        // Anything with a resolved local path is on disk (downloaded now or
        // already cached) — flip those rows to downloaded.
        foreach (var item in items)
        {
            if (downloadedPaths.ContainsKey(item.Name))
            {
                ReportItemStatus(item.Name, "downloaded");
            }
        }

        // Track installed and scheduled items for dependency checking
        // Start with items that are already confirmed installed (from status checks)
        var installedItems = new List<string>();
        var scheduledItems = items.Select(i => i.Name).ToList();
        // Items that failed in this run, so that what requires them is not attempted
        var failedItems = new List<string>();
        var itemIndex = 0;

        // Process each item with full dependency handling
        // This is Go parity: ProcessInstallWithDependencies from process.go
        LogInfo("----------------------------------------------------------------------");
        LogInfo("INSTALLING PACKAGES");
        LogInfo("----------------------------------------------------------------------");
        ReportStatus("Installing...");
        foreach (var item in items)
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (_userStop.IsCancellationRequested)
            {
                LogInfo("Stop requested from GUI - aborting before next item");
                ReportStatus("Cancelled");
                break;
            }

            itemIndex++;
            var progressPercent = (itemIndex * 100) / totalItems;
            var installLabel = !string.IsNullOrEmpty(item.Version)
                ? $"{item.Name} {item.Version}" : item.Name;
            ReportItemStatus(item.Name, "installing");
            ReportDetail($"Installing {installLabel} ({itemIndex}/{totalItems})");
            ReportPercent(progressPercent);

            // Skip if already processed (may have been installed as a dependency)
            if (installedItems.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
            {
                LogDetail($"Skipping {item.Name}: already installed as dependency");
                ReportItemStatus(item.Name, "installed");
                successCount++;
                continue;
            }

            // A scheduled requirement counts as satisfied in CheckDependencies(),
            // so one that already failed has to be caught here.
            // It is recorded as failed so that items.json and the run summary match the GUI.
            var requirementFailure = CatalogService.RequirementFailureOutcome(item, failedItems, DateTime.UtcNow);
            if (requirementFailure != null)
            {
                var skipReason = requirementFailure.ErrorMessage;
                outcomes.Add(requirementFailure);
                ConsoleLogger.Error($"Skipping {item.Name}: {skipReason}");
                ReportItemStatus(item.Name, "failed", skipReason);
                failedItems.Add(item.Name);
                failCount++;
                continue;
            }

            var success = await ProcessInstallWithDependenciesAsync(
                item.Name,
                installedItems,
                scheduledItems,
                downloadedPaths,
                outcomes,
                cancellationToken);

            var failureDetail = success ? null : SummarizeFailure(
                outcomes.LastOrDefault(o =>
                    string.Equals(o.Name, item.Name, StringComparison.OrdinalIgnoreCase) && !o.Success)?.ErrorMessage);
            ReportItemStatus(item.Name, success ? "installed" : "failed", failureDetail);

            if (success)
            {
                successCount++;
            }
            else
            {
                failCount++;
                failedItems.Add(item.Name);
            }
        }

        LogInfo($"Installation summary: {successCount} succeeded, {failCount} failed");
        return outcomes;
    }

    /// <summary>
    /// Whether this run is in provisioning mode. An expired flag is removed and logged.
    /// </summary>
    private bool ResolveProvisioningMode()
    {
        var path = Cimian.Core.CimianPaths.ProvisioningFlagFile;
        if (Cimian.Core.Services.ProvisioningMode.IsActive(path, DateTime.UtcNow, out var setAt))
        {
            LogInfo($"Provisioning mode is on (set {setAt?.ToLocalTime():yyyy-MM-dd HH:mm}): install_window is not enforced this run");
            _sessionLogger?.Log("INFO", "Provisioning mode: install_window not enforced");
            return true;
        }

        if (setAt != null)
        {
            ConsoleLogger.Warn($"Provisioning flag set {setAt.Value.ToLocalTime():yyyy-MM-dd HH:mm} is older than {Cimian.Core.Services.ProvisioningMode.MaxAge.TotalDays:F0} days; removing it and enforcing install_window");
            _sessionLogger?.Log("WARN", "Expired provisioning flag removed");
            try { Cimian.Core.Services.ProvisioningMode.Clear(path); }
            catch (Exception ex) { ConsoleLogger.Warn($"Could not remove expired provisioning flag: {ex.Message}"); }
        }
        return false;
    }

    /// <summary>
    /// Removes the provisioning flag when the run converged: nothing deferred, nothing
    /// failed, and the ClientIdentifier on disk is still the one the run started with.
    /// </summary>
    private void ClearProvisioningModeIfConverged(string? clientIdentifierAtStart, bool allSucceeded)
    {
        string? clientIdentifierNow;
        try
        {
            clientIdentifierNow = _configService.LoadConfig(_configPath).ClientIdentifier;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Could not re-read configuration; keeping provisioning mode: {ex.Message}");
            return;
        }

        if (!Cimian.Core.Services.ProvisioningMode.HasConverged(
                clientIdentifierAtStart, clientIdentifierNow, _deferredByName.Count, allSucceeded))
        {
            LogInfo("Provisioning mode stays on: this run deferred or failed items, or the manifest changed");
            return;
        }

        try
        {
            if (Cimian.Core.Services.ProvisioningMode.Clear(Cimian.Core.CimianPaths.ProvisioningFlagFile))
            {
                LogInfo("Provisioning complete: install_window is enforced from the next run");
                _sessionLogger?.Log("INFO", "Provisioning mode cleared: device converged");
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Could not clear provisioning flag: {ex.Message}");
        }
    }

    /// <summary>
    /// Downloads the installers of items install_window deferred, so that when the window
    /// opens the run only installs. The install path verifies the cached copy against the
    /// catalog hash and reuses it.
    /// </summary>
    private async Task PrecacheWindowDeferredItemsAsync(
        List<CatalogItem> deferred,
        CancellationToken cancellationToken)
    {
        var items = deferred
            .Where(i => !string.IsNullOrEmpty(i.Installer?.Location))
            .ToList();
        if (items.Count == 0) return;

        LogInfo("----------------------------------------------------------------------");
        LogInfo("PRECACHING INSTALL_WINDOW ITEMS");
        LogInfo("----------------------------------------------------------------------");
        LogInfo($"Precaching {items.Count} item(s) deferred by install_window...");
        _sessionLogger?.Log("INFO", $"Precaching {items.Count} install_window items");
        await PrecacheItemsAsync(items, cancellationToken);
    }

    private async Task PrecacheItemsAsync(List<CatalogItem> items, CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            if (cancellationToken.IsCancellationRequested) break;

            LogInfo($"    Precaching: {item.Name} v{item.Version}");
            var path = await _downloadService.DownloadItemAsync(item, cancellationToken: cancellationToken);

            if (!string.IsNullOrEmpty(path))
            {
                LogInfo($"    Precached: {item.Name} -> {path}");
                _sessionLogger?.Log("INFO", $"Precached {item.Name} v{item.Version}");
            }
            else
            {
                ConsoleLogger.Warn($"Failed to precache {item.Name}");
                _sessionLogger?.Log("WARN", $"Failed to precache {item.Name} v{item.Version}");
            }
        }
    }

    /// <summary>
    /// Downloads optional items marked with precache=true to local cache without installing.
    /// Munki parity: precache key causes the installer to be downloaded proactively
    /// so it's ready when the user requests the item from Managed Software Center.
    /// </summary>
    private async Task PrecacheOptionalItemsAsync(
        List<ManifestItem> manifestItems,
        Dictionary<string, CatalogItem> catalogMap,
        CancellationToken cancellationToken)
    {
        var precacheItems = new List<CatalogItem>();

        foreach (var mi in manifestItems)
        {
            if (string.IsNullOrEmpty(mi.Name)) continue;
            if (!string.Equals(mi.Action, "optional", StringComparison.OrdinalIgnoreCase)) continue;

            var key = mi.Name.ToLowerInvariant();
            if (!catalogMap.TryGetValue(key, out var cat)) continue;
            if (!cat.Precache || !cat.InstallableConditionMet) continue;

            // Skip script-only items (no installer to download)
            if (string.IsNullOrEmpty(cat.Installer?.Location)) continue;

            // Skip if already cached
            var cachePath = _downloadService.GetCachePath(cat);
            if (File.Exists(cachePath)) continue;

            precacheItems.Add(cat);
        }

        if (precacheItems.Count == 0) return;

        LogInfo("----------------------------------------------------------------------");
        LogInfo("PRECACHING OPTIONAL ITEMS");
        LogInfo("----------------------------------------------------------------------");
        LogInfo($"Precaching {precacheItems.Count} optional item(s)...");
        _sessionLogger?.Log("INFO", $"Precaching {precacheItems.Count} optional items");
        await PrecacheItemsAsync(precacheItems, cancellationToken);
    }

    #region Dependency-Aware Installation (Go parity: pkg/process/process.go)

    /// <summary>
    /// Process installation of an item with full dependency handling.
    /// This handles: requires dependencies, legacy dependencies, and update_for items.
    /// Migrated from Go: ProcessInstallWithDependencies() - process.go lines 490-610
    /// </summary>
    /// <param name="itemName">The name of the item to install</param>
    /// <param name="installedItems">List of currently installed items (for dependency checking)</param>
    /// <param name="scheduledItems">List of items scheduled for installation (mutable, grows as dependencies are processed)</param>
    /// <param name="downloadedPaths">Dictionary of already downloaded file paths</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if installation succeeded (including all dependencies), false otherwise</returns>
    private async Task<bool> ProcessInstallWithDependenciesAsync(
        string itemName,
        List<string> installedItems,
        List<string> scheduledItems,
        Dictionary<string, string> downloadedPaths,
        List<ItemOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        LogDetail($"ProcessInstallWithDependencies: {itemName}");

        // Get the item from catalog
        var key = itemName.ToLowerInvariant();
        if (!_catalogMap.TryGetValue(key, out var item))
        {
            ConsoleLogger.Error($"Item not found in catalog: {itemName}");
            return false;
        }

        var systemArch = StatusService.GetSystemArchitecture();

        // Check architecture support
        if (!CatalogService.SupportsArchitecture(item, systemArch))
        {
            LogInfo($"Skipping {item.Name}: architecture mismatch (system: {systemArch})");
            return true; // Not an error, just skipped
        }

        if (!IsEligibleForOsVersion(item, out var osReason, out var osReasonCode))
        {
            LogInfo($"Skipping {item.Name}: {osReason}");
            _sessionLogger?.LogStatusCheck(
                item.Name,
                item.Version,
                "skipped",
                osReason,
                osReasonCode,
                DetectionMethod.None,
                null,
                false);
            return true;
        }

        if (!IsEligibleForAgentVersion(item, out var agentSkipReason, out var agentSkipCode))
        {
            LogInfo($"Skipping {item.Name}: {agentSkipReason}");
            _sessionLogger?.LogStatusCheck(
                item.Name,
                item.Version,
                "skipped",
                agentSkipReason,
                agentSkipCode,
                DetectionMethod.None,
                null,
                false);
            return true;
        }

        if (!MeetsInstallableCondition(item, out var conditionReason, out var conditionCode))
        {
            LogInfo($"Skipping {item.Name}: {conditionReason}");
            _sessionLogger?.LogStatusCheck(
                item.Name,
                item.Version,
                "skipped",
                conditionReason,
                conditionCode,
                DetectionMethod.None,
                null,
                false);
            return true;
        }

        // Check and install requires dependencies first
        if (item.Requires.Count > 0)
        {
            LogDetail($"Processing requires dependencies for {itemName}: {string.Join(", ", item.Requires)}");
            var missingDeps = CatalogService.CheckDependencies(item, installedItems, scheduledItems);

            if (missingDeps.Count > 0)
            {
                LogInfo($"Found {missingDeps.Count} missing dependencies for {itemName}: {string.Join(", ", missingDeps)}");
            }

            foreach (var dep in missingDeps)
            {
                LogInfo($"Installing required dependency: {dep} (for {itemName})");

                // Parse dependency name (may have version)
                var (depName, _) = CatalogService.SplitNameAndVersion(dep);

                // Check if dependency exists in catalog
                var depKey = depName.ToLowerInvariant();
                if (!_catalogMap.TryGetValue(depKey, out var depItem))
                {
                    ConsoleLogger.Error($"Required dependency not found in catalog: {depName} (for {itemName})");
                    return false;
                }

                // Verify the dependency actually needs install — defer to its own
                // installs array / installcheck_script / receipts (Munki parity).
                // CheckDependencies() only consults in-memory lists; without this the
                // dep gets reinstalled every run when not yet recorded as installed.
                var depStatus = _statusService.CheckStatus(depItem, "install", _config.CachePath);
                if (!depStatus.NeedsAction)
                {
                    LogDetail($"Dependency {depName} already installed: {depStatus.Reason}");
                    if (!installedItems.Contains(depItem.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        installedItems.Add(depItem.Name);
                    }
                    if (!scheduledItems.Contains(dep, StringComparer.OrdinalIgnoreCase))
                    {
                        scheduledItems.Add(dep);
                    }
                    continue;
                }

                if (IsDeferred(depItem.Name))
                {
                    ConsoleLogger.Error($"Required dependency deferred: {depName} (for {itemName})");
                    outcomes.Add(CatalogService.RequirementFailureOutcome(item, dep, DateTime.UtcNow));
                    return false;
                }

                // Download the dependency if not already downloaded
                if (!downloadedPaths.ContainsKey(depItem.Name))
                {
                    var depDownloads = await _downloadService.DownloadItemsAsync(new List<CatalogItem> { depItem }, null, cancellationToken);
                    foreach (var kvp in depDownloads)
                    {
                        downloadedPaths[kvp.Key] = kvp.Value;
                    }
                }

                // Recursively process the dependency
                var newScheduled = new List<string>(scheduledItems) { dep };
                // The catalog is keyed by name, so a requires entry that carries a version is looked up by its name.
                if (!await ProcessInstallWithDependenciesAsync(depItem.Name, installedItems, newScheduled, downloadedPaths, outcomes, cancellationToken))
                {
                    ConsoleLogger.Error($"Failed to install required dependency: {dep}");
                    outcomes.Add(CatalogService.RequirementFailureOutcome(item, dep, DateTime.UtcNow));
                    return false;
                }

                // Add to scheduled items for future dependency checks
                if (!scheduledItems.Contains(dep, StringComparer.OrdinalIgnoreCase))
                {
                    scheduledItems.Add(dep);
                }

                LogDetail($"Successfully processed dependency: {dep} (for {itemName})");
            }
        }

        // Install the main item
        LogInfo($"Installing: {item.Name} v{item.Version}");

        // Check for blocking apps
        if (_installerService.CheckBlockingApps(item, out var runningApps))
        {
            var blockingAppsStr = string.Join(", ", runningApps);
            ConsoleLogger.Warn($"Skipping {item.Name}: blocking apps running: {blockingAppsStr}");
            
            // Log with status reason tracking
            _sessionLogger?.LogInstallWithReason(
                item.Name,
                item.Version,
                "install",
                "blocked",
                $"Waiting for {blockingAppsStr} to close",
                $"Waiting for {blockingAppsStr} to close",
                Cimian.Core.Models.StatusReasonCode.BlockingApps,
                Cimian.Core.Models.DetectionMethod.None);
            
            return false;
        }

        // Get downloaded file path (may be null for script-only items)
        downloadedPaths.TryGetValue(item.Name, out var localFile);

        // Guard: file-based installer types must have a valid downloaded file
        var installerType = (item.Installer?.Type ?? "").ToLowerInvariant();
        var requiresFile = installerType is not ("nopkg" or "script");
        if (requiresFile && string.IsNullOrEmpty(localFile))
        {
            var msg = $"Download missing for {item.Name} — cannot install {installerType} without a local file";
            ConsoleLogger.Error(msg);
            _sessionLogger?.LogInstall(item.Name, item.Version, "install", "failed", msg);
            outcomes.Add(new ItemOutcome(item.Name, item.Version, "install", false, msg, DateTime.UtcNow));
            return false;
        }

        var (success, output, warningMessage) = await _installerService.InstallAsync(item, localFile ?? "", cancellationToken);

        // Convergence verification: a successful install must flip its own
        // installcheck to "no action needed", or the pkgsinfo is provably broken
        // and would loop every session until the counting thresholds gag it with
        // a generic warning 3+ sessions later. Prove it here, on the first
        // install, with a message that names the actual defect. Items whose
        // restart_action finalizes at reboot are the legitimate exception.
        string? convergenceWarning = null;
        var convergencePendingRestart = false;
        Cimian.Core.Models.InstallTrigger? convergenceTrigger = null;
        if (success && warningMessage == null)
        {
            (convergenceWarning, convergencePendingRestart, convergenceTrigger) = VerifyConvergence(item);
        }

        var convergenceCause = convergenceWarning != null && convergenceTrigger != null
            ? $"Needs install because {convergenceTrigger.Describe()}"
            : null;
        outcomes.Add(new ItemOutcome(item.Name, item.Version, "install", success, success ? null : output, DateTime.UtcNow,
            warningMessage ?? convergenceWarning,
            warningMessage != null ? null : convergenceCause));

        if (success)
        {
            LogSuccess($"Installed: {item.Name} v{item.Version}");
            
            // Track restart_action (Munki parity: requires_restart check)
            if (RequiresRestart(item))
            {
                _restartNeeded = true;
                LogInfo($"Restart required after installing {item.Name} (restart_action: {item.RestartAction})");
                _sessionLogger?.Log("INFO", $"Restart required: {item.Name} (restart_action: {item.RestartAction})");
            }
            else if (RequiresLogout(item))
            {
                _logoutNeeded = true;
                LogInfo($"Logout required after installing {item.Name} (restart_action: {item.RestartAction})");
                _sessionLogger?.Log("INFO", $"Logout required: {item.Name} (restart_action: {item.RestartAction})");
            }
            
            // Log structured event for external monitoring with reason tracking
            _sessionLogger?.LogInstallWithReason(
                item.Name,
                item.Version,
                "install",
                "completed",
                $"Successfully installed {item.Name} v{item.Version}",
                $"Installation completed successfully",
                Cimian.Core.Models.StatusReasonCode.InstallCompleted,
                Cimian.Core.Models.DetectionMethod.None,
                item.Version);

            // Record successful install for loop guard tracking. When the postinstall
            // self-reported a Warning via the CIMIAN-WARNING marker, this isn't a real
            // install attempt for loop-detection purposes — the script ran successfully
            // but the system is in a known-bad state awaiting external remediation
            // (e.g. SecureBoot, BIOS password). Counting these would suppress packages
            // whose only job is to keep flagging the unremediated state.
            _loopGuard?.RecordAttempt(
                item.Name,
                item.Version,
                success: true,
                ComputeCatalogFingerprint(item),
                selfReportedWarning: warningMessage != null,
                trigger: TakeInstallTrigger(item.Name),
                loopExempt: item.OnDemand || item.Recurring);

            // Act on the convergence verdict from above.
            if (convergencePendingRestart)
            {
                LogInfo($"{item.Name} installed but is finalized by a reboot (restart_action: {item.RestartAction}) — reinstalls deferred until the machine restarts");
                _loopGuard?.RecordPendingRestart(item.Name, item.Version, ComputeCatalogFingerprint(item));
            }
            else if (convergenceWarning != null)
            {
                ConsoleLogger.Warn(convergenceWarning);
                if (convergenceCause != null)
                {
                    ConsoleLogger.Warn(convergenceCause);
                }
                _loopGuard?.MarkNonConverged(item.Name, item.Version, ComputeCatalogFingerprint(item), _config.LoopReprobeHours, convergenceTrigger);
            }

            // Add to installed items
            if (!installedItems.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
            {
                installedItems.Add(item.Name);
            }
        }
        else
        {
            ConsoleLogger.Error($"Failed to install {item.Name}: {output}");
            
            // Log structured event for failure with reason tracking
            _sessionLogger?.LogInstallWithReason(
                item.Name,
                item.Version,
                "install",
                "failed",
                $"Failed to install {item.Name}",
                output,
                Cimian.Core.Models.StatusReasonCode.CheckFailed,
                Cimian.Core.Models.DetectionMethod.None,
                null,
                output);

            // Record failed install for loop guard tracking
            _loopGuard?.RecordAttempt(item.Name, item.Version, success: false, ComputeCatalogFingerprint(item),
                trigger: TakeInstallTrigger(item.Name),
                loopExempt: item.OnDemand || item.Recurring);
            return false;
        }

        // Look for updates that should be applied after this install
        var updateList = CatalogService.LookForUpdates(item.Name, _catalogMap);
        if (updateList.Count > 0)
        {
            LogDetail($"Found {updateList.Count} update_for items for {item.Name}: {string.Join(", ", updateList)}");
        }

        foreach (var updateItemName in updateList)
        {
            LogInfo($"Installing update for {item.Name}: {updateItemName}");

            // Check if update item needs action
            var updateKey = updateItemName.ToLowerInvariant();
            if (_catalogMap.TryGetValue(updateKey, out var updateItem))
            {
                var status = _statusService.CheckStatus(updateItem, "install", _config.CachePath);
                if (status.NeedsAction && !IsDeferred(updateItem.Name))
                {
                    // Download the update item if not already downloaded
                    if (!downloadedPaths.ContainsKey(updateItem.Name))
                    {
                        var updateDownloads = await _downloadService.DownloadItemsAsync(new List<CatalogItem> { updateItem }, null, cancellationToken);
                        foreach (var kvp in updateDownloads)
                        {
                            downloadedPaths[kvp.Key] = kvp.Value;
                        }
                    }

                    // Process the update item (which may have its own dependencies)
                    if (!await ProcessInstallWithDependenciesAsync(updateItemName, installedItems, scheduledItems, downloadedPaths, outcomes, cancellationToken))
                    {
                        LogInfo($"[WARNING] Failed to install update item: {updateItemName} (continuing)");
                        // Don't fail the main install just because an update_for item failed
                    }
                }
                else
                {
                    LogDetail(status.NeedsAction
                        ? $"Update item {updateItemName} is deferred"
                        : $"Update item {updateItemName} doesn't need action: {status.Reason}");
                }
            }
        }

        return true;
    }

    /// <summary>Removes one item. A failed or skipped removal returns false.</summary>
    private async Task<bool> UninstallItemAsync(
        CatalogItem item,
        List<ItemOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        // Check for blocking apps
        if (_installerService.CheckBlockingApps(item, out var runningApps))
        {
            ConsoleLogger.Warn($"Skipping {item.Name}: blocking apps running: {string.Join(", ", runningApps)}");
            return false;
        }

        LogInfo($"Removing: {item.Name}");
        ReportItemStatus(item.Name, "removing");
        var (success, output) = await _installerService.UninstallAsync(item, cancellationToken);
        outcomes.Add(new ItemOutcome(item.Name, item.Version, "remove", success, success ? null : output, DateTime.UtcNow));
        ReportItemStatus(item.Name, success ? "removed" : "failed", success ? null : SummarizeFailure(output));

        if (success)
        {
            LogSuccess($"Removed: {item.Name}");
            
            // Track the removal restart action (Munki parity: requiresRestartForUninstall
            // prefers RestartActionForUninstall and falls back to RestartAction)
            var removalAction = item.EffectiveRestartAction(removal: true);
            if (RequiresRestart(removalAction))
            {
                _restartNeeded = true;
                LogInfo($"Restart required after removing {item.Name} (restart_action: {removalAction})");
                _sessionLogger?.Log("INFO", $"Restart required: {item.Name} (restart_action: {removalAction})");
            }
            else if (RequiresLogout(removalAction))
            {
                _logoutNeeded = true;
                LogInfo($"Logout required after removing {item.Name} (restart_action: {removalAction})");
                _sessionLogger?.Log("INFO", $"Logout required: {item.Name} (restart_action: {removalAction})");
            }

            return true;
        }
        else
        {
            ConsoleLogger.Error($"Failed to remove {item.Name}: {output}");
            return false;
        }
    }

    #endregion

    private async Task<List<ItemOutcome>> PerformUninstallsAsync(
        List<CatalogItem> items,
        CancellationToken cancellationToken)
    {
        LogInfo($"Removing {items.Count} items...");

        var outcomes = new List<ItemOutcome>();
        var notRemoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The plan put each item after what requires it and what updates it.
        foreach (var item in items)
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (_userStop.IsCancellationRequested)
            {
                LogInfo("Stop requested from GUI - aborting before next removal");
                ReportStatus("Cancelled");
                break;
            }

            var blocker = _removalPlan.GetValueOrDefault(item.Name)?.WaitsFor.FirstOrDefault(notRemoved.Contains);
            if (blocker != null)
            {
                var message = $"Not removed: {blocker}, which requires or updates it, was not removed";
                ConsoleLogger.Error($"{item.Name}: {message}");
                outcomes.Add(new ItemOutcome(item.Name, item.Version, "remove", false, message, DateTime.UtcNow));
                ReportItemStatus(item.Name, "failed", message);
                notRemoved.Add(item.Name);
                continue;
            }

            if (!await UninstallItemAsync(item, outcomes, cancellationToken))
            {
                notRemoved.Add(item.Name);
            }
        }

        LogInfo($"Uninstall summary: {items.Count - notRemoved.Count} succeeded, {notRemoved.Count} failed");
        return outcomes;
    }

    /// <summary>Whether a cached catalog is kept for this run: only SYSTEM and Administrators can change it.</summary>
    internal Func<string, bool> TrustCachedCatalog { get; set; } =
        path => ManagedInstallsSecurity.IsSafeToExecute(path, out _);

    private void CleanManifestsAndCatalogsPreRun()
    {
        try
        {
            // Empty the folder rather than recreate it, so it keeps the permissions repair's
            // SYSTEM and Administrators only ACL: a user able to open a catalog could hold it.
            // Cached catalogs that only an administrator could have written stay, so a failed
            // download has a previous copy to fall back to.
            if (Directory.Exists(_config.CatalogsPath))
            {
                foreach (var entry in new DirectoryInfo(_config.CatalogsPath).EnumerateFileSystemInfos())
                {
                    if (entry is FileInfo file && (file.Attributes & FileAttributes.ReparsePoint) == 0
                        && file.Extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
                        && TrustCachedCatalog(file.FullName)) continue;
                    if (entry is DirectoryInfo dir && (dir.Attributes & FileAttributes.ReparsePoint) == 0) dir.Delete(true);
                    else entry.Delete();
                }
            }
            Directory.CreateDirectory(_config.CatalogsPath);
            LogDebug($"Cleaned and recreated directory dirPath: {_config.CatalogsPath}");

            if (Directory.Exists(_config.ManifestsPath))
            {
                Directory.Delete(_config.ManifestsPath, true);
            }
            Directory.CreateDirectory(_config.ManifestsPath);
            LogDebug($"Cleaned and recreated directory dirPath: {_config.ManifestsPath}");
        }
        catch (Exception ex)
        {
            LogDebug($"Failed to clean pre-run directories: {ex.Message}");
        }
    }

    private void HandlePreflightFailure(string output)
    {
        var action = _config.PreflightFailureAction.ToLowerInvariant();

        switch (action)
        {
            case "abort":
                ConsoleLogger.Error($"Preflight script failed: {output}");
                ConsoleLogger.Error("Aborting due to PreflightFailureAction=abort");
                throw new Exception("Preflight script failed");

            case "warn":
                ConsoleLogger.Warn($"Preflight script failed: {output}");
                ConsoleLogger.Warn("Continuing despite preflight failure (PreflightFailureAction=warn)");
                break;

            default: // "continue"
                ConsoleLogger.Warn($"Preflight script failed: {output}");
                ConsoleLogger.Warn("Continuing with software updates (PreflightFailureAction=continue)");
                break;
        }
    }

    /// <summary>
    /// Log a plain message (always shown)
    /// </summary>
    private void Log(string message = "")
    {
        ConsoleLogger.Log(message);
    }

    private void LogInfo(string message)
    {
        ConsoleLogger.Info(message);
    }

    private void LogDetail(string message)
    {
        ConsoleLogger.Detail(message);
    }

    private void LogDebug(string message)
    {
        ConsoleLogger.Debug(message);
    }

    private void LogSuccess(string message)
    {
        ConsoleLogger.Success(message);
    }

    private void LogWarn(string message)
    {
        ConsoleLogger.Warn(message);
    }

    private void LogError(string message)
    {
        ConsoleLogger.Error(message);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (value.Length <= maxLength) return value;
        return value[..(maxLength - 3)] + "...";
    }

    #region Verbose Output Methods (Go Parity)
    
    /// <summary>
    /// Gets the running agent version string from assembly metadata.
    /// CI builds embed yyyy.MM.dd.HHmm via AssemblyInformationalVersion, but
    /// dev builds may fall back to AssemblyFileVersion (e.g. 1.0.0.0).
    /// </summary>
    private static string GetFormattedVersion() => VersionService.GetRunningAgentVersion();
    
    /// <summary>
    /// Prints the verbose header banner - matches Go output with timestamps
    /// </summary>
    private void PrintVerboseHeader()
    {
        var version = GetFormattedVersion();
        
        Log($"Cimian version is {version}");
        Log();
        LogInfo("================================================================================");
        LogInfo("CIMIAN MANAGED SOFTWARE UPDATE - VERBOSE MODE");
        LogInfo($"Version: {version}");
        LogInfo("================================================================================");
        Log();
    }
    
    /// <summary>
    /// Prints the system configuration block - matches Go output with timestamps
    /// </summary>
    private void PrintSystemConfiguration()
    {
        LogInfo("================================================================================");
        LogInfo("SYSTEM CONFIGURATION");
        LogInfo("================================================================================");
        LogInfo($"Verbosity Level: {_verbosity}");
        LogInfo($"Log Level: {(_verbosity >= 2 ? "DEBUG" : "INFO")}");
        LogInfo($"Working Directory: {Environment.CurrentDirectory}");
        LogInfo($"Config Path: {_configPath}");
        LogInfo($"Cache Path: {_config.CachePath}");
        LogInfo($"Software Repo URL: {_config.SoftwareRepoURL}");
        LogInfo($"Repository Format: {_config.DescribeRepoFormat()}");
        LogInfo($"Client Identifier: {_config.ClientIdentifier}");
        LogInfo("================================================================================");
        Log();
    }
    
    /// <summary>
    /// Prints the manifest hierarchy tree - matches Go output
    /// </summary>
    private void PrintManifestHierarchy(List<ManifestItem> manifestItems, Dictionary<string, CatalogItem> catalogMap)
    {
        // Group items by source manifest
        var manifestCounts = new Dictionary<string, int>();
        var manifestPackages = new Dictionary<string, List<ManifestItem>>();
        
        foreach (var item in manifestItems)
        {
            var source = string.IsNullOrEmpty(item.SourceManifest) ? "Unknown" : item.SourceManifest;
            
            if (!manifestCounts.ContainsKey(source))
            {
                manifestCounts[source] = 0;
                manifestPackages[source] = new List<ManifestItem>();
            }
            
            if (item.Action?.ToLowerInvariant() == "install")
            {
                manifestPackages[source].Add(item);
            }
            manifestCounts[source]++;
        }
        
        Log("----------------------------------------------------------------------");
        Log("MANIFEST HIERARCHY");
        Log("----------------------------------------------------------------------");
        
        // Build hierarchy tree
        var tree = BuildManifestHierarchy(manifestCounts, manifestPackages);
        PrintManifestTree(tree, "", true, manifestPackages, catalogMap);
        
        Log();
    }
    
    /// <summary>
    /// The versions shown after an item in the manifest tree: " (installed → catalog)",
    /// with "not installed" when the status check found it absent, or " (catalog)" when
    /// nothing reports the installed version.
    /// </summary>
    private string VersionLabel(string name, Dictionary<string, CatalogItem> catalogMap)
    {
        if (!catalogMap.TryGetValue(name.ToLowerInvariant(), out var item) || string.IsNullOrEmpty(item.Version))
            return "";

        if (!InstalledByStatusCheck(item))
            return $" (not installed → {item.Version})";

        var installed = ResolveInstalledVersion(item.Name, null, item.Version);
        return string.IsNullOrEmpty(installed)
            ? $" ({item.Version})"
            : $" ({installed} → {item.Version})";
    }

    private class ManifestNode
    {
        public string Name { get; set; } = "";
        public int Count { get; set; }
        public Dictionary<string, ManifestNode> Children { get; set; } = new();
    }
    
    private ManifestNode BuildManifestHierarchy(Dictionary<string, int> counts, Dictionary<string, List<ManifestItem>> packages)
    {
        var root = new ManifestNode { Name = "root" };
        
        // Core manifests first (not part of client identifier hierarchy)
        var coreManifests = new[] { "ManagementTools", "ManagementPrefs", "CoreApps", "CoreDrivers" };
        
        foreach (var manifest in coreManifests)
        {
            if (counts.ContainsKey(manifest) || packages.ContainsKey(manifest))
            {
                var packageCount = packages.TryGetValue(manifest, out var pkgs) ? pkgs.Count : 0;
                root.Children[manifest] = new ManifestNode 
                { 
                    Name = manifest, 
                    Count = packageCount
                };
            }
        }
        
        // Build client identifier hierarchy (e.g., Assigned/Staff/IT/Example/Desktop)
        var clientId = _config.ClientIdentifier;
        if (!string.IsNullOrEmpty(clientId))
        {
            var parts = clientId.Split('/');
            var current = root;
            
            // Add to last core manifest's children (CoreManifest)
            if (root.Children.TryGetValue("ManagementTools", out var managementNode))
            {
                var coreManifestNode = new ManifestNode { Name = "CoreManifest", Count = 1 };
                managementNode.Children["CoreManifest"] = coreManifestNode;
                current = coreManifestNode;
            }
            
            foreach (var part in parts)
            {
                if (string.IsNullOrEmpty(part)) continue;
                
                var packageCount = packages.TryGetValue(part, out var pkgs) ? pkgs.Count : 0;
                
                if (!current.Children.ContainsKey(part))
                {
                    current.Children[part] = new ManifestNode 
                    { 
                        Name = part, 
                        Count = packageCount
                    };
                }
                current = current.Children[part];
            }
        }
        
        return root;
    }
    
    private void PrintManifestTree(ManifestNode node, string prefix, bool isLast, Dictionary<string, List<ManifestItem>> packages, Dictionary<string, CatalogItem> catalogMap)
    {
        if (node.Name == "root")
        {
            var names = node.Children.Keys.ToList();
            for (int i = 0; i < names.Count; i++)
            {
                PrintManifestTree(node.Children[names[i]], "", i == names.Count - 1, packages, catalogMap);
            }
            return;
        }
        
        var connector = isLast ? "└─" : "├─";
        var childPrefix = prefix + (isLast ? "   " : "│  ");
        
        // Calculate items count
        var itemCount = node.Count + node.Children.Count;
        if (packages.TryGetValue(node.Name, out var pkgs))
        {
            itemCount = pkgs.Count + node.Children.Count;
        }
        
        Log($"{prefix}{connector} {node.Name} [{itemCount} items]");
        
        // Print packages for this manifest
        if (packages.TryGetValue(node.Name, out var manifestPkgs) && manifestPkgs.Count > 0)
        {
            for (int i = 0; i < manifestPkgs.Count; i++)
            {
                var isLastPkg = i == manifestPkgs.Count - 1 && node.Children.Count == 0;
                var pkgConnector = isLastPkg ? "└─" : "├─";
                Log($"{childPrefix}{pkgConnector} {Truncate(manifestPkgs[i].Name, 30)}{VersionLabel(manifestPkgs[i].Name, catalogMap)}");
            }
        }
        
        // Print children
        var childNames = node.Children.Keys.ToList();
        for (int i = 0; i < childNames.Count; i++)
        {
            PrintManifestTree(node.Children[childNames[i]], childPrefix, i == childNames.Count - 1, packages, catalogMap);
        }
    }

    /// <summary>
    /// Returns only manifest items present in the loaded catalog map for this device,
    /// and emits an INFO log for each item that's in the manifest but absent from that
    /// map. The map is built by <see cref="CatalogService.LoadCatalogsAsync"/>, which
    /// includes only items from the device's subscribed catalogs that also pass the
    /// architecture filter — both reasons can cause exclusion here.
    /// </summary>
    private List<ManifestItem> FilterToDeviceCatalog(
        List<ManifestItem> items,
        Dictionary<string, CatalogItem> catalogMap,
        string sectionLabel)
    {
        var inCatalog = new List<ManifestItem>(items.Count);
        foreach (var item in items)
        {
            if (catalogMap.TryGetValue(item.Name, out _))
            {
                inCatalog.Add(item);
            }
            else
            {
                // Mirror CatalogService.LoadCatalogsAsync defaulting: empty config
                // resolves to ["Production"] at load time, so report that here too.
                var effectiveCatalogs = _config.Catalogs.Count > 0
                    ? _config.Catalogs
                    : new List<string> { "Production" };
                var catalogList = string.Join(", ", effectiveCatalogs);
                LogInfo($"{sectionLabel}: '{item.Name}' is in the manifest but not in this device's loaded catalog(s) [{catalogList}] — excluded from display");
            }
        }
        return inCatalog;
    }

    /// <summary>The --checkonly report: the manifest hierarchy and the status tables.</summary>
    internal void PrintCheckOnlyReport(
        List<ManifestItem> displayItems,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall,
        Dictionary<string, CatalogItem> catalogMap)
    {
        PrintManifestHierarchy(displayItems, catalogMap);
        PrintManagedInstallsTable(displayItems, toInstall, toUpdate, catalogMap);
        PrintManagedUpdatesTable(displayItems, toUpdate, catalogMap);
        PrintManagedUninstallsTable(displayItems, toUninstall, catalogMap);
        PrintInstallOrder(toInstall, toUpdate, catalogMap);
    }

    /// <summary>
    /// Lists the pending installs and updates in the order a run installs them: every
    /// item after the items it requires.
    /// </summary>
    private void PrintInstallOrder(
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        Dictionary<string, CatalogItem> catalogMap)
    {
        var ordered = CatalogService.OrderByRequires(toInstall.Concat(toUpdate), catalogMap);
        if (ordered.Count == 0) return;

        Log("----------------------------------------------------------------------");
        Log($"INSTALL ORDER ({ordered.Count} items)");
        Log("----------------------------------------------------------------------");
        for (var i = 0; i < ordered.Count; i++)
        {
            Log($"{i + 1}. {ordered[i].Name} v{ordered[i].Version}");
        }
    }

    /// <summary>
    /// Prints the managed installs status table - matches Go output
    /// </summary>
    private void PrintManagedInstallsTable(
        List<ManifestItem> manifestItems, 
        List<CatalogItem> toInstall, 
        List<CatalogItem> toUpdate,
        Dictionary<string, CatalogItem> catalogMap)
    {
        // Filter to install actions only
        var managedInstalls = manifestItems
            .Where(m => m.Action?.ToLowerInvariant() == "install")
            .ToList();

        if (managedInstalls.Count == 0) return;

        // Only filter when a catalog map was actually loaded. An empty map (e.g.
        // catalog download failed) keeps the prior behavior of showing the section
        // rather than silently hiding everything.
        if (catalogMap.Count > 0)
        {
            managedInstalls = FilterToDeviceCatalog(managedInstalls, catalogMap, "MANAGED INSTALLS");
            if (managedInstalls.Count == 0) return;
        }

        // Build status for each item
        var packageStatuses = new List<(string Name, string Version, string Status)>();
        var toInstallNames = toInstall.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
        var toUpdateNames = toUpdate.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
        
        foreach (var item in managedInstalls)
        {
            var name = item.Name;
            var version = "Unknown";
            var status = "Installed";
            
            // Get catalog version
            if (catalogMap.TryGetValue(name.ToLowerInvariant(), out var catalogItem))
            {
                version = catalogItem.Version;
            }
            
            // Determine status
            if (toInstallNames.Contains(name.ToLowerInvariant()))
            {
                status = "Pending Install";
            }
            else if (toUpdateNames.Contains(name.ToLowerInvariant()))
            {
                status = "Pending Update";
            }
            else if (catalogItem != null && !InstalledByStatusCheck(catalogItem))
            {
                status = "Not Installed";
            }

            // Annotate items deferred by install_window
            if (catalogItem?.InstallWindow != null 
                && !catalogItem.InstallWindow.IsWithinWindow(DateTime.Now) && status.StartsWith("Pending"))
            {
                status = $"Deferred ({catalogItem.InstallWindow})";
            }
            
            packageStatuses.Add((name, version, status));
        }
        
        // Sort: Installed first, then Pending Install, then Pending Update, then Deferred
        var statusPriority = new Dictionary<string, int>
        {
            { "Installed", 1 },
            { "Pending Install", 2 },
            { "Pending Update", 3 }
        };
        
        packageStatuses = packageStatuses
            .OrderBy(p => statusPriority.TryGetValue(p.Status, out var priority) ? priority : 99)
            .ThenBy(p => p.Name)
            .ToList();
        
        Log("----------------------------------------------------------------------");
        Log($"MANAGED INSTALLS ({managedInstalls.Count} items)");
        Log("----------------------------------------------------------------------");
        Log($"{"Package Name",-27} | {"Version",-17} | {"Status",-15}");
        Log("----------------------------------------------------------------------");
        
        foreach (var (name, version, status) in packageStatuses)
        {
            Log($"{Truncate(name, 25),-27} | {Truncate(version, 15),-17} | {status,-15}");
        }
    }

    /// <summary>
    /// Prints the managed updates status table - for items from managed_updates section
    /// This matches Go behavior which shows a separate section for managed_updates items
    /// </summary>
    private void PrintManagedUpdatesTable(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toUpdate,
        Dictionary<string, CatalogItem> catalogMap)
    {
        // Filter to update actions only (from managed_updates)
        var managedUpdates = manifestItems
            .Where(m => m.Action?.ToLowerInvariant() == "update")
            .ToList();

        if (managedUpdates.Count == 0) return;

        if (catalogMap.Count > 0)
        {
            managedUpdates = FilterToDeviceCatalog(managedUpdates, catalogMap, "MANAGED UPDATES");
            if (managedUpdates.Count == 0) return;
        }

        // Build status for each item
        var packageStatuses = new List<(string Name, string Version, string Status)>();
        var toUpdateNames = toUpdate.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
        
        foreach (var item in managedUpdates)
        {
            var name = item.Name;
            var version = "Unknown";
            var status = "Installed";
            
            // Get catalog version
            if (catalogMap.TryGetValue(name.ToLowerInvariant(), out var catalogItem))
            {
                version = catalogItem.Version;
            }
            
            // Determine status
            if (toUpdateNames.Contains(name.ToLowerInvariant()))
            {
                status = "Pending Update";
            }
            else if (_absentManagedUpdates.ContainsKey(name))
            {
                // Skipped: managed_updates only patches what is installed.
                status = "Not Installed";
            }
            else if (_brokenCheckManagedUpdates.ContainsKey(name))
            {
                status = "Check Failed";
            }

            // Annotate items deferred by install_window
            if (catalogItem?.InstallWindow != null
                && !catalogItem.InstallWindow.IsWithinWindow(DateTime.Now) && status.StartsWith("Pending"))
            {
                status = $"Deferred ({catalogItem.InstallWindow})";
            }
            
            packageStatuses.Add((name, version, status));
        }
        
        // Sort: Installed first, then Pending Update, then Deferred
        packageStatuses = packageStatuses
            .OrderBy(p => p.Status == "Installed" ? 0 : p.Status.StartsWith("Pending") ? 1 : 2)
            .ThenBy(p => p.Name)
            .ToList();
        
        Log("----------------------------------------------------------------------");
        Log($"MANAGED UPDATES ({managedUpdates.Count} items)");
        Log("----------------------------------------------------------------------");
        
        foreach (var (name, version, status) in packageStatuses)
        {
            Log($"{Truncate(name, 25),-27} | {Truncate(version, 15),-17} | {status,-15}");
        }
    }

    /// <summary>
    /// Prints the managed uninstalls status table - for items from managed_uninstalls section
    /// This matches Go behavior which shows a separate section for managed_uninstalls items
    /// </summary>
    private void PrintManagedUninstallsTable(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toUninstall,
        Dictionary<string, CatalogItem> catalogMap)
    {
        // Filter to uninstall actions only (from managed_uninstalls)
        var managedUninstalls = manifestItems
            .Where(m => m.Action?.ToLowerInvariant() == "uninstall")
            .ToList();

        if (managedUninstalls.Count == 0) return;

        if (catalogMap.Count > 0)
        {
            managedUninstalls = FilterToDeviceCatalog(managedUninstalls, catalogMap, "MANAGED UNINSTALLS");
            if (managedUninstalls.Count == 0) return;
        }

        // Build status for each item
        var packageStatuses = new List<(string Name, string Version, string Status)>();
        var toUninstallNames = toUninstall.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
        
        foreach (var item in managedUninstalls)
        {
            var name = item.Name;
            var version = "Unknown";
            var status = "Removed";
            
            // Get catalog version
            if (catalogMap.TryGetValue(name.ToLowerInvariant(), out var catalogItem))
            {
                version = catalogItem.Version;
            }
            
            // Determine status - if in toUninstall list, it's still installed and pending removal
            if (toUninstallNames.Contains(name.ToLowerInvariant()))
            {
                status = "Pending Removal";
            }
            
            packageStatuses.Add((name, version, status));
        }
        
        // Sort: Removed first, then Pending Removal
        packageStatuses = packageStatuses
            .OrderBy(p => p.Status == "Removed" ? 0 : 1)
            .ThenBy(p => p.Name)
            .ToList();
        
        Log("----------------------------------------------------------------------");
        Log($"MANAGED UNINSTALLS ({managedUninstalls.Count} items)");
        Log("----------------------------------------------------------------------");
        
        foreach (var (name, version, status) in packageStatuses)
        {
            Log($"{Truncate(name, 25),-27} | {Truncate(version, 15),-17} | {status,-15}");
        }
    }
    
    #endregion

    #region Status Reporter Methods (GUI integration)

    /// <summary>
    /// Reports a status message to the GUI (main headline)
    /// </summary>
    private void ReportStatus(string message)
    {
        _statusReporter?.Message(message);
    }

    /// <summary>
    /// Reports a detail message to the GUI (secondary text)
    /// </summary>
    private void ReportDetail(string message)
    {
        _statusReporter?.Detail(message);
    }

    /// <summary>
    /// Reports progress percentage to the GUI
    /// </summary>
    private void ReportPercent(int percent)
    {
        _statusReporter?.Percent(percent);
    }

    /// <summary>
    /// Reports a per-item lifecycle stage to the GUI (pending, downloading,
    /// downloaded, installing, installed, removing, removed, failed) so the
    /// Updates list can render live status on each row.
    /// </summary>
    private void ReportItemStatus(string itemName, string stage, string? detail = null)
    {
        _statusReporter?.ItemStatus(itemName, stage, detail);
    }

    /// <summary>
    /// Condenses an installer's raw failure output into a short, user-readable
    /// reason for the GUI and problem_items — exit code first, with a plain-English
    /// gloss for the common MSI codes so users can report a meaningful issue
    /// instead of "Will be installed" that never changes.
    /// </summary>
    private static string? SummarizeFailure(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return null;

        var firstLine = rawOutput
            .Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0) ?? rawOutput.Trim();

        var match = System.Text.RegularExpressions.Regex.Match(firstLine, @"-?\d{3,5}");
        if (match.Success && int.TryParse(match.Value, out var code))
        {
            var gloss = code switch
            {
                1603 => "fatal error during installation (often a leftover/partial prior install)",
                1618 => "another installation is already in progress",
                1619 => "installer package could not be opened",
                1620 => "installer package could not be opened (invalid)",
                1622 => "error opening installation log file",
                1625 => "installation forbidden by system policy",
                1638 => "another version of this product is already installed",
                1639 => "invalid command line argument",
                1641 => "success, and the installer has started a restart",
                3010 => "success, but a restart is required",
                _ => null
            };
            return gloss != null ? $"Exit code {code} - {gloss}" : $"Exit code {code}";
        }

        // No numeric code (script/exe message) — surface a trimmed first line.
        return firstLine.Length > 200 ? firstLine[..200] + "..." : firstLine;
    }

    /// <summary>
    /// Reports an error to the GUI
    /// </summary>
    private void ReportError(string message)
    {
        _statusReporter?.Error(message);
    }

    #endregion

    #region Session Logging Helpers

    /// <summary>
    /// Collects current session items data and passes to SessionLogger for items.json generation.
    /// Go parity: main.go lines 3308-3430 where SessionPackageInfo is collected for each manifest item.
    /// Excludes MDM profiles/apps (managed externally) - those are filtered by SessionLogger.
    /// </summary>
    /// <summary>
    /// Items pulled out of the action lists this run because they were deferred:
    /// name -> the kind of action that was deferred, and why.
    /// </summary>
    /// <remarks>
    /// Deferral removes the item from toInstall/toUpdate/toUninstall, which used to
    /// erase every trace of it from the reported status. CollectSessionItems then saw
    /// no outcome and no pending flag and fell through to the resolver's "Installed"
    /// default, so a package the status check had just declared missing was reported
    /// to the fleet as installed. Every install_window package on a machine that
    /// checks in during the day was affected. Keep the deferral so the reported
    /// status can stay truthful.
    /// </remarks>
    private readonly Dictionary<string, (string Kind, string Reason, string ReasonCode)> _deferredByName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers that <paramref name="item"/> was deferred out of <paramref name="list"/>,
    /// so the reported status can say "Pending" with a reason instead of defaulting to
    /// "Installed".
    /// </summary>
    /// <summary>
    /// Room an item needs free. With installed_size (kilobytes): the download plus the installed
    /// software plus 100 MB, as Munki counts it. Without it: twice installer.size (bytes).
    /// </summary>
    internal static long RequiredDiskBytes(CatalogItem item)
    {
        var download = Math.Max(item.Installer.Size ?? 0, 0);
        const long margin = 100L * 1024 * 1024;

        if (item.InstalledSize is > 0 and var installedKb)
        {
            var installed = Math.Min(installedKb, long.MaxValue / 4096) * 1024;
            return Math.Min(download, long.MaxValue / 4) + installed + margin;
        }

        return Math.Min(download, long.MaxValue / 2) * 2;
    }

    /// <summary>
    /// Defers installs and updates that need more room than the disk has.
    /// </summary>
    internal void DeferForDiskSpace(List<CatalogItem> toInstall, List<CatalogItem> toUpdate)
    {
        foreach (var list in new[] { toInstall, toUpdate })
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var item = list[i];
                var required = RequiredDiskBytes(item);
                if (StatusService.HasSufficientDiskSpace(required, null, out var available)) continue;

                var reason = $"Insufficient disk space (needs {required / (1024 * 1024)}MB free, have {available / (1024 * 1024)}MB)";
                LogInfo($"Deferred: {item.Name} v{item.Version} ({reason})");
                _sessionLogger?.LogStatusCheck(
                    item.Name, item.Version, "deferred",
                    reason,
                    Cimian.Core.Models.StatusReasonCode.DiskSpace,
                    Cimian.Core.Models.DetectionMethod.None, null, true);
                RecordDeferral(item, list, toInstall, toUpdate, reason, Cimian.Core.Models.StatusReasonCode.DiskSpace);
                list.RemoveAt(i);
            }
        }
    }

    private List<string> _mandatedNames = new();

    /// <summary>Items an administrator requires to be present, as MergeSelfServeInto reads them.</summary>
    private static List<string> MandatedNames(IEnumerable<ManifestItem> items) => items
        .Where(m => m.Action?.ToLowerInvariant() is "install" or "profile" or "app"
            && !m.PromotedFromOptional && m.SourceManifest != "dependency")
        .Select(m => m.Name)
        .ToList();

    // This run's removals and what was refused, by name.
    private readonly Dictionary<string, PlannedRemoval> _removalPlan = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _removalRefusals = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Adds to the removals what has to go with them (see <see cref="RemovalPlanner"/>), in
    /// removal order, drops the ones that are refused, and leaves out installs and updates of
    /// anything that is being removed or requires something that is.
    /// </summary>
    internal void PlanRemovals(
        List<ManifestItem> manifestItems,
        Dictionary<string, CatalogItem> catalogMap,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall)
    {
        var entries = manifestItems
            .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Without every manifest, what holds an item is not known, so a user's removal waits
        // for a run that has them all. The request stays in SelfServeManifest.yaml.
        if (_manifestService.FetchFailed)
        {
            for (var i = toUninstall.Count - 1; i >= 0; i--)
            {
                var item = toUninstall[i];
                if (entries.GetValueOrDefault(item.Name)?.IsSelfServeRemoval != true) continue;

                const string reason = "A manifest could not be fetched; the removal is tried again on the next run";
                LogInfo($"Deferred removal of {item.Name} v{item.Version}: {reason}");
                _sessionLogger?.LogStatusCheck(
                    item.Name, item.Version, "deferred",
                    reason,
                    Cimian.Core.Models.StatusReasonCode.RemovalBlocked,
                    Cimian.Core.Models.DetectionMethod.None, null, true);
                _deferredByName[item.Name] = ("uninstall", reason, Cimian.Core.Models.StatusReasonCode.RemovalBlocked);
                toUninstall.RemoveAt(i);
            }
        }

        // Only administrator removals are left in this list on such a run.
        var requested = toUninstall.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        HashSet<string> Held(Func<ManifestItem, bool> counts)
        {
            var seeds = InstallSeeds(manifestItems, catalogMap, counts);
            return WithRequirements(seeds, catalogMap);
        }

        // Munki processes managed_uninstalls before managed_updates and Self Service, so only
        // managed_installs holds an item against them. A Self Service removal comes last.
        var managed = Held(m => m.Action?.ToLowerInvariant() == "install" && !m.PromotedFromOptional);
        // A user's removal, and an automatic one, never takes what an administrator requires,
        // whether or not this computer meets that item's conditions today.
        var mandated = WithRequirements(MandatedSeeds(manifestItems), catalogMap);
        var anyInstall = Held(Installs);
        anyInstall.UnionWith(mandated);
        // Automatic removals are of items no manifest names, so what any listed item needs stays.
        var automatic = Held(m => Installs(m) && !requested.Contains(m.Name));
        automatic.UnionWith(mandated);

        var planner = new RemovalPlanner(catalogMap,
            item => _statusService.FindInstalled(item, _config.CachePath), requested, _manifestService.FetchFailed);
        foreach (var item in toUninstall)
        {
            var entry = entries.GetValueOrDefault(item.Name);
            var held = entry?.Action?.ToLowerInvariant() != "uninstall" ? automatic
                : entry.IsSelfServeRemoval ? anyInstall
                : managed;
            planner.Add(item, held);
        }

        _removalPlan.Clear();
        _removalRefusals.Clear();
        foreach (var (name, why) in planner.Refusals)
        {
            ConsoleLogger.Warn($"Will not remove {name}: {why}");
            _sessionLogger?.LogStatusCheck(
                name, catalogMap.GetValueOrDefault(name.ToLowerInvariant())?.Version ?? "", "warning",
                $"Not removed: {why}", Cimian.Core.Models.StatusReasonCode.RemovalBlocked,
                Cimian.Core.Models.DetectionMethod.None, null, false);
            if (requested.Contains(name)) _removalRefusals[name] = $"Not removed: {why}";
        }

        foreach (var removal in planner.Removals)
        {
            var name = removal.Item.Name;
            _removalPlan[name] = removal;
            if (removal.Reason == null) continue;

            LogInfo($"Also removing {name}: {removal.Reason}");
            _sessionLogger?.LogStatusCheck(
                name, removal.Item.Version, "pending", removal.Reason, removal.ReasonCode!,
                Cimian.Core.Models.DetectionMethod.None, null, true);
            if (entries.TryGetValue(name, out var entry))
                entry.Action = "uninstall";
            else
                manifestItems.Add(new ManifestItem { Name = name, Action = "uninstall", SourceManifest = "dependency" });
        }

        toUninstall.Clear();
        toUninstall.AddRange(planner.Removals.Select(r => r.Item));

        // As Munki's processInstall refuses what has been processed for removal.
        var gone = manifestItems
            .Where(m => m.Action?.ToLowerInvariant() == "uninstall" && !m.IsSelfServeRemoval)
            .Select(m => m.Name)
            .Concat(_removalPlan.Keys)
            .Where(name => !managed.Contains(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? GoneRequirement(CatalogItem item, HashSet<string> seen)
        {
            foreach (var entry in item.Requires)
            {
                var (name, _) = CatalogService.SplitNameAndVersion(entry);
                if (gone.Contains(entry)) return entry;
                if (gone.Contains(name)) return name;
                if (seen.Add(name) && catalogMap.TryGetValue(name.ToLowerInvariant(), out var next)
                    && GoneRequirement(next, seen) is { } found)
                    return found;
            }
            return null;
        }

        foreach (var list in new[] { toInstall, toUpdate })
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var item = list[i];
                if (managed.Contains(item.Name)) continue;

                var requirement = gone.Contains(item.Name) ? item.Name : GoneRequirement(item, new(StringComparer.OrdinalIgnoreCase));
                if (requirement == null) continue;

                var reason = requirement == item.Name
                    ? "Not installed: it is being removed"
                    : $"Not installed: it requires {requirement}, which is being removed";
                LogInfo($"{item.Name}: {reason}");
                // A removal of the same name keeps its own record.
                if (!_removalPlan.ContainsKey(item.Name))
                    RecordDeferral(item, list, toInstall, toUpdate, reason, Cimian.Core.Models.StatusReasonCode.DependencyMissing);
                list.RemoveAt(i);
            }
        }
    }

    private static bool Installs(ManifestItem m) => m.Action?.ToLowerInvariant() is "install" or "update";

    /// <summary>The listed items this computer can have that <paramref name="counts"/> picks.</summary>
    private List<string> InstallSeeds(
        List<ManifestItem> manifestItems,
        Dictionary<string, CatalogItem> catalogMap,
        Func<ManifestItem, bool> counts) => manifestItems
        .Where(m => m.SourceManifest != "dependency" && counts(m))
        .Where(m => !_absentManagedUpdates.ContainsKey(m.Name))
        .Where(m => catalogMap.TryGetValue(m.Name.ToLowerInvariant(), out var cat)
            && IsEligibleForOsVersion(cat, out _, out _)
            && IsEligibleForAgentVersion(cat, out _, out _)
            && MeetsInstallableCondition(cat, out _, out _))
        .Select(m => m.Name)
        .ToList();

    private List<string> MandatedSeeds(List<ManifestItem> manifestItems) =>
        _mandatedNames.Concat(MandatedNames(manifestItems)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// What installs hold on to: the seeds, what they require and their updates (Munki's
    /// processed_installs).
    /// </summary>
    private static HashSet<string> WithRequirements(List<string> seeds, Dictionary<string, CatalogItem> catalogMap) =>
        seeds.Concat(CatalogService.BuildDependencyClosure(seeds, catalogMap))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Holds back a removal while something that has to be removed before it is deferred.
    /// </summary>
    internal void DeferRemovalsWaitingOnDeferred(List<CatalogItem> toUninstall)
    {
        // The list is in removal order, so one pass reaches everything further down.
        for (var i = 0; i < toUninstall.Count; i++)
        {
            var item = toUninstall[i];
            var blocker = _removalPlan.GetValueOrDefault(item.Name)?.WaitsFor.FirstOrDefault(name =>
                _deferredByName.TryGetValue(name, out var deferral) && deferral.Kind == "uninstall");
            if (blocker == null) continue;

            var reason = $"Waiting on {blocker}: {_deferredByName[blocker].Reason}";
            LogInfo($"Deferred removal of {item.Name} v{item.Version} ({reason})");
            _sessionLogger?.LogStatusCheck(
                item.Name, item.Version, "deferred",
                reason,
                Cimian.Core.Models.StatusReasonCode.DependencyMissing,
                Cimian.Core.Models.DetectionMethod.None, null, true);
            _deferredByName[item.Name] = ("uninstall", reason, Cimian.Core.Models.StatusReasonCode.DependencyMissing);
            toUninstall.RemoveAt(i--);
        }
    }

    private bool IsDeferred(string name) =>
        _deferredByName.TryGetValue(name, out var deferral) && deferral.Kind != "uninstall";

    /// <summary>
    /// Holds back every install and update that requires a deferred item, directly or through
    /// another held one, and records what it is waiting on.
    /// </summary>
    internal void DeferDependentsOfDeferred(List<CatalogItem> toInstall, List<CatalogItem> toUpdate)
    {
        bool held;
        do
        {
            held = false;
            foreach (var list in new[] { toInstall, toUpdate })
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var item = list[i];
                    var blocker = item.Requires
                        .Select(r => CatalogService.SplitNameAndVersion(r).name)
                        .FirstOrDefault(IsDeferred);
                    if (blocker == null) continue;

                    var reason = $"Waiting on {blocker}: {_deferredByName[blocker].Reason}";
                    LogInfo($"Deferred: {item.Name} v{item.Version} ({reason})");
                    _sessionLogger?.LogStatusCheck(
                        item.Name, item.Version, "deferred",
                        reason,
                        Cimian.Core.Models.StatusReasonCode.DependencyMissing,
                        Cimian.Core.Models.DetectionMethod.None, null, true);
                    RecordDeferral(item, list, toInstall, toUpdate, reason, Cimian.Core.Models.StatusReasonCode.DependencyMissing);
                    list.RemoveAt(i);
                    held = true;
                }
            }
        }
        while (held);
    }

    private void RecordDeferral(
        CatalogItem item,
        List<CatalogItem> list,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        string reason,
        string reasonCode)
    {
        var kind = ReferenceEquals(list, toInstall) ? "install"
                 : ReferenceEquals(list, toUpdate) ? "update"
                 : "uninstall";
        _deferredByName[item.Name] = (kind, reason, reasonCode);
    }

    private void CollectSessionItems(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall,
        Dictionary<string, CatalogItem> catalogMap,
        IReadOnlyDictionary<string, ItemOutcome> outcomesByName,
        IReadOnlyDictionary<string, (string Reason, string? Cause, string? InstalledVersion, bool WasUpdate, bool PendingRestart)> loopSuppressedByName)
    {
        if (_sessionLogger == null) return;

        _sessionLogger.SetCurrentSessionItems(
            BuildSessionItems(manifestItems, toInstall, toUpdate, toUninstall, catalogMap, outcomesByName, loopSuppressedByName));

        // Surface LoopGuard suppressions for reports/loop_suppressed.json. Pulled from
        // LoopGuard rather than this run's list so packages suppressed in earlier runs
        // (still active backoff) also appear.
        if (_loopGuard != null)
        {
            _sessionLogger.SetCurrentLoopSuppressed(_loopGuard.GetSuppressedReport());
        }
    }

    /// <summary>The items.json item list for this run, one record per manifest item.</summary>
    internal List<SessionPackageInfo> BuildSessionItems(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall,
        Dictionary<string, CatalogItem> catalogMap,
        IReadOnlyDictionary<string, ItemOutcome> outcomesByName,
        IReadOnlyDictionary<string, (string Reason, string? Cause, string? InstalledVersion, bool WasUpdate, bool PendingRestart)> loopSuppressedByName)
    {
        var toInstallNames = toInstall.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
        var toUpdateNames = toUpdate.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
        var toUninstallNames = toUninstall.Select(i => i.Name.ToLowerInvariant()).ToHashSet();

        var items = new List<SessionPackageInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mi in manifestItems)
        {
            if (string.IsNullOrEmpty(mi.Name) || !seen.Add(mi.Name))
                continue;

            var action = ReportedAction(mi);
            var key = mi.Name.ToLowerInvariant();

            // A managed_updates item that is not installed was not processed, so, as
            // in Munki, it is not reported. Without this it would reach the resolver
            // with no outcome and no pending flag and be reported as "Installed".
            if (action == "update" && _absentManagedUpdates.ContainsKey(mi.Name))
                continue;

            // Determine item type (Go parity: determineItemType mapping)
            var itemType = action switch
            {
                "install" => "managed_installs",
                "update" => "managed_updates",
                "uninstall" => "managed_uninstalls",
                "profile" => "managedprofile",
                "app" => "managedapp",
                _ => "managed_installs"
            };

            var version = "";
            var displayName = mi.Name;
            if (catalogMap.TryGetValue(key, out var catItem))
            {
                version = catItem.Version;
                if (!string.IsNullOrEmpty(catItem.DisplayName))
                    displayName = catItem.DisplayName;
            }

            // LoopGuard suppression takes precedence: the item was deliberately not
            // acted on, but it is broken — surface as Warning so dashboards flag it.
            // Keep the conditional short-circuited so suppressed items don't fall
            // through to outcome/plan logic below.
            // Pending-restart deferrals share the channel but are NOT warnings: the
            // install succeeded and a reboot finalizes it — surface as Pending.
            if (loopSuppressedByName.TryGetValue(key, out var suppression))
            {
                items.Add(new SessionPackageInfo
                {
                    Name = mi.Name,
                    Version = version,
                    Status = suppression.PendingRestart ? "Pending" : "Warning",
                    ItemType = itemType,
                    DisplayName = displayName,
                    InstalledVersion = suppression.InstalledVersion ?? ResolveInstalledVersion(mi.Name, null, version),
                    WarningMessage = suppression.PendingRestart ? null : JoinWarnings(suppression.Reason, suppression.Cause),
                    WarningMessages = suppression.PendingRestart ? null : WarningList(suppression.Reason, suppression.Cause),
                    StatusReason = JoinWarnings(suppression.Reason, suppression.Cause),
                    StatusReasonCode = suppression.PendingRestart
                        ? Cimian.Core.Models.StatusReasonCode.PendingReboot
                        : Cimian.Core.Models.StatusReasonCode.LoopSuppressed,
                    DetectionMethod = Cimian.Core.Models.DetectionMethod.None,
                    // Mark as touched this run so DataExporter stamps last_seen_in_session.
                    // Distinct from install/update/remove so consumers can filter on it.
                    ActionPerformed = suppression.PendingRestart ? "restart_deferred" : "loop_suppressed",
                    OutcomeTimestamp = DateTime.UtcNow
                });
                continue;
            }

            // A present managed_updates item whose status check failed was left alone.
            // Report the check's error, as a warning, rather than "Installed".
            if (action == "update" && _brokenCheckManagedUpdates.TryGetValue(mi.Name, out var brokenCheck))
            {
                items.Add(new SessionPackageInfo
                {
                    Name = mi.Name,
                    Version = version,
                    Status = "Warning",
                    ItemType = itemType,
                    DisplayName = displayName,
                    InstalledVersion = ResolveInstalledVersion(mi.Name, null, version),
                    WarningMessage = brokenCheck.Reason,
                    WarningMessages = WarningList(brokenCheck.Reason, null),
                    StatusReason = brokenCheck.Reason,
                    StatusReasonCode = brokenCheck.ReasonCode,
                    DetectionMethod = Cimian.Core.Models.DetectionMethod.None
                });
                continue;
            }

            // An item deferred this run was removed from the action lists, so without
            // this it would reach the resolver with no outcome and no pending flag and
            // be reported as "Installed" - the exact opposite of the truth for an
            // install_window package that is not on the machine yet.
            if (_deferredByName.TryGetValue(mi.Name, out var deferral)
                && !outcomesByName.ContainsKey(key))
            {
                items.Add(new SessionPackageInfo
                {
                    Name = mi.Name,
                    Version = version,
                    Status = SessionItemStatusResolver.ResolveDeferred(deferral.Kind),
                    ItemType = itemType,
                    DisplayName = displayName,
                    InstalledVersion = ResolveInstalledVersion(mi.Name, null, version),
                    StatusReason = deferral.Reason,
                    StatusReasonCode = deferral.ReasonCode,
                    DetectionMethod = Cimian.Core.Models.DetectionMethod.None,
                    ActionPerformed = "deferred",
                    OutcomeTimestamp = DateTime.UtcNow
                });
                continue;
            }

            // Determine status — prefer the actual install/uninstall outcome over the
            // pre-install plan. Only fall back to "Pending …" when nothing was attempted.
            var hadOutcome = outcomesByName.TryGetValue(key, out var outcome) && outcome is not null;

            // No action was taken on the item, so report what the status check found
            // instead of assuming it is installed. As in Munki, which reports from
            // installInfo, an optional or default_installs item that is not installed was
            // not processed and is not reported, and a managed install or Self Service
            // request that is not installed is still to be installed.
            if (!hadOutcome
                && catItem != null
                && action is ("install" or "update" or "optional" or "default")
                && !toInstallNames.Contains(key)
                && !toUpdateNames.Contains(key)
                && !InstalledByStatusCheck(catItem))
            {
                // An item its installable_condition keeps off this computer is not pending.
                if (action != "install" || !catItem.InstallableConditionMet)
                    continue;

                var notInstalled = _checkedStatus[catItem.Name];
                items.Add(new SessionPackageInfo
                {
                    Name = mi.Name,
                    Version = version,
                    Status = "Pending Install",
                    ItemType = itemType,
                    DisplayName = displayName,
                    InstalledVersion = ResolveInstalledVersion(mi.Name, null, version),
                    StatusReason = $"Not installed, and not installed this run ({notInstalled.Reason})",
                    StatusReasonCode = Cimian.Core.Models.StatusReasonCode.NotInstalled,
                    DetectionMethod = notInstalled.DetectionMethod
                });
                continue;
            }
            if (!hadOutcome && action == "uninstall" && _removalRefusals.TryGetValue(mi.Name, out var refusal))
            {
                items.Add(new SessionPackageInfo
                {
                    Name = mi.Name,
                    Version = version,
                    Status = "Warning",
                    ItemType = itemType,
                    DisplayName = displayName,
                    InstalledVersion = ResolveInstalledVersion(mi.Name, null, version),
                    WarningMessage = refusal,
                    WarningMessages = [refusal],
                    StatusReason = refusal,
                    StatusReasonCode = Cimian.Core.Models.StatusReasonCode.RemovalBlocked,
                    DetectionMethod = Cimian.Core.Models.DetectionMethod.None
                });
                continue;
            }

            // An item to be removed that this run neither removed nor queued is not
            // necessarily gone: it may be uninstallable: false or otherwise refused.
            if (!hadOutcome
                && catItem != null
                && action == "uninstall"
                && !toUninstallNames.Contains(key))
            {
                if (!_checkedRemoval.TryGetValue(catItem.Name, out var removal))
                    removal = CheckRemovalStatus(catItem);

                var checkFailed = removal.Status == "error";
                // The removal check also answers "nothing to remove" for a copy that is
                // there but out of date, so ask the install check what it saw.
                var leftBehind = false;
                if (!removal.NeedsAction && !checkFailed && string.IsNullOrEmpty(catItem.UninstallcheckScript))
                {
                    if (!_checkedStatus.TryGetValue(catItem.Name, out var installCheck))
                    {
                        installCheck = _statusService.CheckStatus(catItem, "install", _config.CachePath);
                        RememberStatus(catItem.Name, installCheck);
                    }
                    leftBehind = installCheck.ReasonCode is Cimian.Core.Models.StatusReasonCode.VersionOutdated
                        or Cimian.Core.Models.StatusReasonCode.UpdateAvailable
                        or Cimian.Core.Models.StatusReasonCode.HashMismatch;
                }

                if (removal.NeedsAction || checkFailed || leftBehind)
                {
                    var queuable = removal.NeedsAction && catItem.IsUninstallable();
                    var reason = checkFailed ? removal.Reason
                        : catItem.IsUninstallable() ? "Still installed, and not removed this run"
                        : "Still installed: it is uninstallable: false, or has no way to be removed";
                    items.Add(new SessionPackageInfo
                    {
                        Name = mi.Name,
                        Version = version,
                        Status = checkFailed ? "Warning" : queuable ? "Pending Removal" : "Installed",
                        ItemType = itemType,
                        DisplayName = displayName,
                        InstalledVersion = removal.InstalledVersion ?? ResolveInstalledVersion(mi.Name, null, version),
                        WarningMessage = checkFailed ? reason : null,
                        StatusReason = reason,
                        StatusReasonCode = leftBehind ? _checkedStatus[catItem.Name].ReasonCode : removal.ReasonCode,
                        DetectionMethod = removal.DetectionMethod
                    });
                    continue;
                }
            }

            var status = SessionItemStatusResolver.Resolve(
                hadOutcome ? outcome : null,
                isPendingInstall:   toInstallNames.Contains(key),
                isPendingUpdate:    toUpdateNames.Contains(key),
                isPendingUninstall: toUninstallNames.Contains(key),
                manifestAction:     action);

            // A postinstall Warning outcome (exit code 2 or CIMIAN-WARNING: marker)
            // overrides the resolver's Installed/Pending status. The install itself
            // succeeded (Success=true) but operationally needs follow-up — e.g.
            // "BIOS password did not match" for firmware pkginfos. Hard failures
            // continue to flow through ErrorMessage on the existing path.
            var hasWarning = hadOutcome && !string.IsNullOrEmpty(outcome!.WarningMessage);
            var effectiveStatus = hasWarning ? "Warning" : status;

            items.Add(new SessionPackageInfo
            {
                Name = mi.Name,
                Version = hadOutcome && !string.IsNullOrEmpty(outcome!.Version) ? outcome.Version : version,
                Status = effectiveStatus,
                ItemType = itemType,
                DisplayName = displayName,
                InstalledVersion = ResolveInstalledVersion(mi.Name, hadOutcome ? outcome : null, version),
                ErrorMessage = hadOutcome && !outcome!.Success ? outcome.ErrorMessage : null,
                WarningMessage = hasWarning ? JoinWarnings(outcome!.WarningMessage!, outcome.WarningDetail) : null,
                WarningMessages = hasWarning ? WarningList(outcome!.WarningMessage!, outcome.WarningDetail) : null,
                ActionPerformed = hadOutcome ? outcome!.Action : null,
                OutcomeTimestamp = hadOutcome ? outcome!.Timestamp : null,
                StatusReason = action == "uninstall" ? _removalPlan.GetValueOrDefault(mi.Name)?.Reason : null,
                StatusReasonCode = action == "uninstall" ? _removalPlan.GetValueOrDefault(mi.Name)?.ReasonCode : null
            });
        }

        // Dependencies are resolved into the install plan but are not manifest entries, so
        // the loop above never reaches them. A suppressed dependency was therefore absent
        // from items.json entirely — not merely unflagged — which is why several packages
        // sitting in an open suppression window showed up nowhere in the item report.
        foreach (var (key, suppression) in loopSuppressedByName)
        {
            if (!seen.Add(key))
                continue;

            catalogMap.TryGetValue(key, out var suppressedCat);
            items.Add(new SessionPackageInfo
            {
                Name = suppressedCat?.Name ?? key,
                Version = suppressedCat?.Version ?? "",
                Status = suppression.PendingRestart ? "Pending" : "Warning",
                ItemType = "managed_installs",
                DisplayName = string.IsNullOrEmpty(suppressedCat?.DisplayName) ? (suppressedCat?.Name ?? key) : suppressedCat!.DisplayName,
                InstalledVersion = suppression.InstalledVersion ?? ResolveInstalledVersion(suppressedCat?.Name ?? key, null, suppressedCat?.Version ?? ""),
                WarningMessage = suppression.PendingRestart ? null : JoinWarnings(suppression.Reason, suppression.Cause),
                WarningMessages = suppression.PendingRestart ? null : WarningList(suppression.Reason, suppression.Cause),
                StatusReason = JoinWarnings(suppression.Reason, suppression.Cause),
                StatusReasonCode = suppression.PendingRestart
                    ? Cimian.Core.Models.StatusReasonCode.PendingReboot
                    : Cimian.Core.Models.StatusReasonCode.LoopSuppressed,
                DetectionMethod = Cimian.Core.Models.DetectionMethod.None,
                ActionPerformed = suppression.PendingRestart ? "restart_deferred" : "loop_suppressed",
                OutcomeTimestamp = DateTime.UtcNow
            });
        }

        return items;
    }

    /// <summary>
    /// Ends the session with a summary of operations performed
    /// </summary>
    private void EndSessionWithSummary(
        string status, 
        int installCount, 
        int updateCount, 
        int uninstallCount,
        int successCount,
        int failCount,
        List<ManifestItem> manifestItems)
    {
        if (_sessionLogger == null) return;

        var packagesHandled = manifestItems
            .Where(m => !string.IsNullOrEmpty(m.Name))
            .Select(m => m.Name)
            .Distinct()
            .ToList();

        var summary = new SessionLogSummary
        {
            TotalActions = installCount + updateCount + uninstallCount,
            Installs = installCount,
            Updates = updateCount,
            Removals = uninstallCount,
            Successes = successCount,
            Failures = failCount,
            PackagesHandled = packagesHandled
        };

        _sessionLogger.EndSession(status, summary);
    }

    #endregion

    #region InstallInfo.yaml

    /// <summary>
    /// Writes InstallInfo.yaml to ManagedInstalls
    /// the single source of truth for the MSC GUI.
    /// enriches each item with full catalog metadata and
    /// computed status for the GUI to deserialize and render.
    /// </summary>
    private void WriteInstallInfo(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall,
        Dictionary<string, CatalogItem> catalogMap,
        IReadOnlyCollection<ItemOutcome>? outcomes = null)
    {
        try
        {
            var info = BuildInstallInfo(manifestItems, toInstall, toUpdate, toUninstall, catalogMap, outcomes);

            // Serialize and write
            var yaml = YamlUtils.SerializeInstallInfo(info);
            var path = InstallInfoPath;
            File.WriteAllText(path, yaml);

            LogInfo($"Wrote {path}");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Failed to write InstallInfo.yaml: {ex.Message}");
        }
    }

    /// <summary>
    /// Where InstallInfo.yaml is written. It does not follow CachePath: Managed Software
    /// Center runs as the signed-in user, who cannot read the Config.yaml that may set it.
    /// </summary>
    internal string InstallInfoPath => CimianPaths.InstallInfoYaml;

    /// <summary>The InstallInfo.yaml content for this run.</summary>
    internal InstallInfoFile BuildInstallInfo(
        List<ManifestItem> manifestItems,
        List<CatalogItem> toInstall,
        List<CatalogItem> toUpdate,
        List<CatalogItem> toUninstall,
        Dictionary<string, CatalogItem> catalogMap,
        IReadOnlyCollection<ItemOutcome>? outcomes = null)
    {
        {
            var toInstallNames = toInstall.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
            var toUpdateNames = toUpdate.Select(i => i.Name.ToLowerInvariant()).ToHashSet();
            var toUninstallNames = toUninstall.Select(i => i.Name.ToLowerInvariant()).ToHashSet();

            var info = new InstallInfoFile
            {
                LastCheck = DateTime.Now
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var mi in manifestItems)
            {
                if (string.IsNullOrEmpty(mi.Name) || !seen.Add(mi.Name))
                    continue;

                var key = mi.Name.ToLowerInvariant();
                catalogMap.TryGetValue(key, out var cat);

                var action = ReportedAction(mi);

                // An item its installable_condition keeps off this computer is neither offered
                // nor pending. One that is installed anyway stays listed, so it can be removed.
                if (cat is { InstallableConditionMet: false }
                    && action is ("install" or "update" or "optional")
                    && !InstalledByStatusCheck(cat))
                    continue;

                switch (action)
                {
                    case "install":
                    case "update":
                        // managed_updates does not consume the name, so an item also listed
                        // under optional_installs keeps its optional record, installed or not.
                        if (action == "update" && mi.AlsoOptional)
                            info.OptionalInstalls.Add(BuildOptionalInstallRecord(mi.Name, cat, null));

                        // A managed_updates item that is not installed was not processed:
                        // as in Munki, it is on neither managed_updates nor processed_installs.
                        if (action == "update" && _absentManagedUpdates.ContainsKey(mi.Name))
                            break;

                        // Always bookkeep the name as processed.
                        info.ProcessedInstalls.Add(mi.Name);

                        // managed_updates from the manifest is surfaced as a name list.
                        if (action == "update")
                            info.ManagedUpdates.Add(mi.Name);

                        // Re-check status at write time. The toInstall/toUpdate lists were
                        // computed before the install phase ran, so an item installed this
                        // session is no longer pending and must not be written as such.
                        var installCheck = cat != null
                            ? _statusService.CheckStatus(cat, action, _config.CachePath)
                            : null;
                        var installScheduled = toUpdateNames.Contains(key) || toInstallNames.Contains(key);
                        var needsAction = installCheck?.NeedsAction ?? installScheduled;

                        // Targeted runs (--item) schedule only the filtered subset, but a
                        // queued self-serve item outside the filter is still pending — keep
                        // its record so the Updates list survives partial writes.
                        var installPending = needsAction
                            && cat is not { InstallableConditionMet: false }
                            && (installScheduled || mi.PromotedFromOptional);

                        if (installPending)
                        {
                            // Needs install or update this session — full record on managed_installs.
                            var isUpdate = toUpdateNames.Contains(key) || (installCheck?.IsUpdate ?? false);
                            var item = BuildInstallInfoItem(mi.Name, cat);
                            item.Status = isUpdate ? "update-available" : "will-be-installed";
                            item.WillBeInstalled = true;
                            item.NeedsUpdate = isUpdate;
                            item.InstalledVersion = installCheck?.InstalledVersion;
                            item.Installed = !string.IsNullOrEmpty(installCheck?.InstalledVersion);
                            // Checked here rather than read from IdentifyActions: an --item run
                            // still writes a record for a queued request outside the filter.
                            if (cat != null && installCheck != null && IsDeadlineWaived(mi, cat, installCheck))
                                item.ForceInstallAfterDate = null;
                            // A dependency's waiver is decided in ResolveDependencies. Its entry
                            // may be the resolver's own or an absent managed_updates one.
                            else if (!mi.PromotedFromOptional && _deadlineWaivedOptionalInstalls.Contains(mi.Name))
                                item.ForceInstallAfterDate = null;
                            info.ManagedInstalls.Add(item);
                        }
                        // Else: already installed and up-to-date. No pending record is written;
                        // the name on processed_installs is the only trace.

                        // A user-requested optional item stays on the optional list for its
                        // whole lifecycle; its status tracks the pending action.
                        if (mi.PromotedFromOptional)
                        {
                            info.OptionalInstalls.Add(BuildOptionalInstallRecord(
                                mi.Name, cat, installPending ? "will-be-installed" : null));
                        }
                        break;

                    case "uninstall":
                        info.ProcessedUninstalls.Add(mi.Name);

                        // An item is a pending removal only while it is still installed.
                        // CheckStatus(install).NeedsAction == false means the item is
                        // present (same signal BuildOptionalInstallRecord uses for the
                        // Installed flag). Once the uninstall has actually taken it off
                        // the system it is no longer pending, and CleanUpSelfServeUninstalls
                        // (run after the removal phase) drops the managed_uninstalls entry
                        // so it is not re-queued every run. Keying on real install state
                        // avoids the inverted reading of an uninstall status check, where
                        // "not verifiable" (NeedsAction) would read as "still pending".
                        var removalScheduled = toUninstallNames.Contains(key);
                        var stillInstalled = cat != null
                            && !_statusService.CheckStatus(cat, "install", _config.CachePath).NeedsAction;
                        var removalPending = stillInstalled && !_removalRefusals.ContainsKey(mi.Name)
                            && (removalScheduled || mi.PromotedFromOptional);

                        if (removalPending)
                        {
                            var item = BuildInstallInfoItem(mi.Name, cat);
                            item.RestartAction = cat?.EffectiveRestartAction(removal: true);
                            item.Status = "will-be-removed";
                            item.WillBeRemoved = true;
                            item.Installed = true;
                            info.Removals.Add(item);
                        }

                        // A user-removed optional item stays offered on the optional list,
                        // unless its installable_condition keeps it off this computer.
                        if (mi.PromotedFromOptional && (stillInstalled || cat is not { InstallableConditionMet: false }))
                        {
                            info.OptionalInstalls.Add(BuildOptionalInstallRecord(
                                mi.Name, cat, removalPending ? "will-be-removed" : null));
                        }
                        break;

                    case "optional":
                        // Optional installs always appear — with installed/needs_update booleans
                        info.OptionalInstalls.Add(BuildOptionalInstallRecord(mi.Name, cat, null));
                        break;

                    case "default":
                        // Leftover Action=default after seed/merge is a marker only.
                        // Pending installs from a SelfServe seed appear under the
                        // promoted "install" action above.
                        break;
                }
            }

            AddRemovalPreviews(info, manifestItems, catalogMap);

            // Populate featured items from manifest service
            if (_manifestService.FeaturedItems.Count > 0)
            {
                info.FeaturedItems = _manifestService.FeaturedItems.ToList();
                LogInfo($"Featured items: {string.Join(", ", info.FeaturedItems)}");
            }

            // Surface this session's install/uninstall failures as problem_items so
            // the GUI shows them (with the exit code) until the next successful
            // attempt — instead of silently reverting to "Will be installed". This
            // is the durable, user-reportable record of every failure code.
            if (outcomes != null)
            {
                foreach (var o in outcomes.Where(o => !o.Success))
                {
                    catalogMap.TryGetValue(o.Name.ToLowerInvariant(), out var pcat);
                    info.ProblemItems.Add(new InstallInfoProblem
                    {
                        Name = o.Name,
                        DisplayName = pcat?.DisplayName,
                        Version = string.IsNullOrEmpty(o.Version) ? pcat?.Version : o.Version,
                        ErrorMessage = SummarizeFailure(o.ErrorMessage)
                            ?? $"{o.Action} failed",
                        Note = o.ErrorMessage
                    });
                }
            }

            return info;
        }
    }

    /// <summary>
    /// What the engine does with a Self Service removal request (Munki 7 processRemoval).
    /// </summary>
    internal static SelfServeRemovalDecision DecideSelfServeRemoval(CatalogItem? catalogItem,
        Func<bool> needsRemoval, out string reason)
    {
        if (catalogItem == null)
        {
            reason = "it is not in the catalog";
            return SelfServeRemovalDecision.Refused;
        }
        if (!catalogItem.IsUninstallable())
        {
            reason = "it is uninstallable: false, or has no way to be removed";
            return SelfServeRemovalDecision.Refused;
        }
        if (!needsRemoval())
        {
            reason = "it is not installed";
            return SelfServeRemovalDecision.NothingToDo;
        }
        reason = string.Empty;
        return SelfServeRemovalDecision.Remove;
    }

    // Self Service removals that were refused or had nothing to do this run; dropped from
    // SelfServeManifest.yaml at the end so they are not retried every run.
    private readonly Dictionary<string, string> _settledSelfServeRemovals = new(StringComparer.OrdinalIgnoreCase);

    private void RecordSelfServeRemoval(string name, string reason)
    {
        _settledSelfServeRemovals[name] = reason;
        LogInfo($"Self-serve: not removing {name}: {reason}");
    }

    /// <summary>
    /// Consumes self-serve removal requests that have been satisfied: once the
    /// uninstaller for an item the user asked to remove has succeeded, its name is
    /// dropped from SelfServeManifest.managed_uninstalls. Without this a completed
    /// removal is re-queued every run and keeps showing as a pending removal.
    /// Keyed on the uninstall outcome, not a post-removal status check: NSIS
    /// uninstallers relaunch themselves from %TEMP% and the launched process exits
    /// before file deletion finishes, so an immediate "is it still installed?" check
    /// races the deletion. A failed removal (app still present) is retained and
    /// retried next run. Mirrors the reference clean_up_managed_uninstalls.
    /// </summary>
    internal async Task CleanUpSelfServeUninstallsAsync(List<ItemOutcome> uninstallOutcomes)
    {
        var removed = uninstallOutcomes
            .Where(o => o.Success)
            .Select(o => o.Name)
            .Concat(_settledSelfServeRemovals.Keys)
            .Concat(_manifestService.RefusedSelfServeRemovals.Keys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removed.Count == 0) return;

        try
        {
            var svc = CreateSelfServeManifestService();
            var manifest = await svc.LoadAsync();
            var before = manifest.ManagedUninstalls.Count;
            manifest.ManagedUninstalls = manifest.ManagedUninstalls
                .Where(n => !removed.Contains(n))
                .ToList();
            var cleared = before - manifest.ManagedUninstalls.Count;
            if (cleared > 0)
            {
                await svc.SaveAsync(manifest);
                LogInfo($"Self-serve: consumed {cleared} completed removal(s) from SelfServeManifest");
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Self-serve uninstall cleanup failed: {ex.Message}");
        }
    }

    internal static InstallInfoItem BuildInstallInfoItem(string name, CatalogItem? cat)
    {
        var item = new InstallInfoItem
        {
            Name = name,
            Version = cat?.Version ?? "",
            DisplayName = cat?.DisplayName,
            Description = cat?.Description,
            Category = cat?.Category,
            Developer = cat?.Developer,
            Icon = cat?.IconName,
            InstallerItemSize = cat?.Installer?.Size ?? 0,
            Uninstallable = cat?.IsUninstallable() ?? false,
            RestartAction = cat?.RestartAction,
            ForceInstallAfterDate = cat?.ForceInstallAfterDate,
            BlockingApplications = cat?.BlockingApps is { Count: > 0 } apps ? [.. apps] : null,
        };
        return item;
    }

    /// <summary>
    /// Builds the optional_installs record for an item, with live install status.
    /// <paramref name="pendingStatus"/> ("will-be-installed" / "will-be-removed")
    /// overrides the natural status while a user-requested action is pending, so
    /// the software list reflects the in-flight state instead of a stale snapshot.
    /// </summary>
    internal InstallInfoItem BuildOptionalInstallRecord(string name, CatalogItem? cat, string? pendingStatus)
    {
        var optItem = BuildInstallInfoItem(name, cat);
        // Optional Software-tab rows must not carry a force deadline. Munki only
        // shows force_install_after_date on managed_installs pending items; a
        // catalog stamp alone must not banner Self Service titles.
        optItem.ForceInstallAfterDate = null;
        if (cat != null)
        {
            var status = _statusService.CheckStatus(cat, "install", _config.CachePath);
            optItem.Installed = !status.NeedsAction;
            optItem.InstalledVersion = status.InstalledVersion;
            // No update is offered for an item this computer may not install.
            if (status.IsUpdate && !cat.InstallableConditionMet)
            {
                optItem.Installed = true;
                optItem.Status = pendingStatus ?? "installed";
            }
            else
            {
                optItem.NeedsUpdate = status.IsUpdate;
                optItem.Status = pendingStatus ?? (status.NeedsAction
                    ? (status.IsUpdate ? "update-available" : "not-installed")
                    : "installed");
            }

            // Check if installer is precached (already downloaded to local cache)
            if (!string.IsNullOrEmpty(cat.Installer?.Location))
            {
                var cachePath = _downloadService.GetCachePath(cat);
                optItem.Precached = File.Exists(cachePath);
            }
        }
        else
        {
            optItem.Status = pendingStatus ?? "not-installed";
        }

        optItem.WillBeInstalled = pendingStatus == "will-be-installed";
        optItem.WillBeRemoved = pendingStatus == "will-be-removed";
        return optItem;
    }

    internal static bool IsEligibleForAgentVersion(CatalogItem item, out string reason, out string reasonCode)
    {
        reason = string.Empty;
        reasonCode = string.Empty;

        if (string.IsNullOrWhiteSpace(item.MinimumCimianVersion))
        {
            return true;
        }

        var currentVersion = VersionService.GetRunningAgentVersion();
        if (VersionService.CompareVersions(currentVersion, item.MinimumCimianVersion) >= 0)
        {
            return true;
        }

        reason = $"requires Cimian {item.MinimumCimianVersion} or newer, running {currentVersion}";
        reasonCode = StatusReasonCode.AgentVersionTooOld;
        return false;
    }

    /// <summary>
    /// Re-runs the item's install status check immediately after a successful
    /// install to prove the pkgsinfo is self-consistent. A correct pkgsinfo's
    /// installcheck reports "no action needed" once the installer has run; one
    /// that still reports "action needed" will reinstall every session — the
    /// entire install-loop defect class, detected here on session 1 instead of
    /// after 3+ sessions of churn.
    /// Returns (warning, pendingRestart): warning carries the precise defect
    /// message for a broken pkgsinfo; pendingRestart is true for the legitimate
    /// case where the item's restart_action finalizes the install at reboot.
    /// Verification must never fail a completed install — any error here is
    /// swallowed and treated as converged.
    /// </summary>
    /// <summary>
    /// The check that decided an item needs to run, keyed by item name, from the moment
    /// the decision is made until the install records it. LoopGuard needs the cause at
    /// RecordAttempt time, but only IdentifyActions holds the status result that produced
    /// it — without this hand-off the loop warning can report that a package installed
    /// three times and still not say what kept asking for it.
    /// </summary>
    private readonly Dictionary<string, Cimian.Core.Models.InstallTrigger> _installTriggers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What each item's own detection actually found on disk, keyed by item name, so the
    /// session report can state the installed version rather than only the catalog target.
    /// StatusService resolves this during every status check and it was being discarded
    /// the moment the check returned, which left installed_version absent from items.json
    /// for every item and made "is this version really on the machine" unanswerable
    /// downstream.
    /// </summary>
    private readonly Dictionary<string, string> _installedVersions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// This run's status check result for each item, by name: the one planning took, or
    /// one taken for the report where planning checked nothing. Reporting reads it, so an
    /// item no action was taken on is reported as the check found it.
    /// </summary>
    private readonly Dictionary<string, StatusCheckResult> _checkedStatus = new(StringComparer.OrdinalIgnoreCase);

    private void RememberStatus(string name, StatusCheckResult status)
    {
        _checkedStatus[name] = status;
        RememberInstalledVersion(name, status);
    }

    /// <summary>This run's removal check for each managed_uninstalls item.</summary>
    private readonly Dictionary<string, StatusCheckResult> _checkedRemoval = new(StringComparer.OrdinalIgnoreCase);

    private StatusCheckResult CheckRemovalStatus(CatalogItem item) =>
        _checkedRemoval[item.Name] = _statusService.CheckUninstallStatus(item, _config.CachePath);

    /// <summary>
    /// Whether some version of the item is installed, by this run's status check. Used for
    /// items no action was taken on; an item that is installed but out of date counts.
    /// </summary>
    private bool InstalledByStatusCheck(CatalogItem item)
    {
        if (!_checkedStatus.TryGetValue(item.Name, out var status))
        {
            status = _statusService.CheckStatus(item, "install", _config.CachePath);
            RememberStatus(item.Name, status);
        }
        return !status.NeedsAction || status.IsUpdate;
    }

    /// <summary>
    /// Records what a status check found installed. Empty results are not recorded, so a
    /// later check that resolves a version cannot be overwritten by an earlier blank one.
    /// </summary>
    private void RememberInstalledVersion(string name, StatusCheckResult status)
    {
        if (!string.IsNullOrWhiteSpace(status.InstalledVersion))
            _installedVersions[name] = status.InstalledVersion!.Trim();
    }

    /// <summary>
    /// The installed version to report for an item. A run that successfully installed or
    /// updated the item supersedes whatever the pre-install check saw, because that check
    /// ran before the install; anything else falls back to what detection found.
    /// </summary>
    private string? ResolveInstalledVersion(string name, ItemOutcome? outcome, string catalogVersion)
    {
        if (outcome is { Success: true }
            && !string.IsNullOrEmpty(outcome.Action)
            && outcome.Action.ToLowerInvariant() is "install" or "update")
        {
            var installed = !string.IsNullOrEmpty(outcome.Version) ? outcome.Version : catalogVersion;
            if (!string.IsNullOrWhiteSpace(installed))
                return installed.Trim();
        }

        return _installedVersions.TryGetValue(name, out var known) ? known : null;
    }

    /// <summary>
    /// A warning that has a cause is two messages, not one paragraph. Consumers that read
    /// a single string get them joined; consumers that can render a list get the parts.
    /// </summary>
    private static List<string>? WarningList(string message, string? detail)
    {
        if (string.IsNullOrEmpty(message))
            return null;
        var list = new List<string> { message };
        if (!string.IsNullOrEmpty(detail))
            list.Add(detail);
        return list;
    }

    private static string JoinWarnings(string message, string? detail) =>
        string.IsNullOrEmpty(detail) ? message : $"{message}{Environment.NewLine}{detail}";

    private static Cimian.Core.Models.InstallTrigger? TriggerFrom(StatusCheckResult status) =>
        Cimian.Core.Models.InstallTrigger.From(status.ReasonCode, status.DetectionMethod, status.Reason, status.InstalledVersion);

    private void RememberInstallTrigger(string name, StatusCheckResult status)
    {
        var trigger = TriggerFrom(status);
        if (trigger != null)
            _installTriggers[name] = trigger;
    }

    /// <summary>Consumes the remembered trigger for an item, so a later run cannot inherit a stale cause.</summary>
    private Cimian.Core.Models.InstallTrigger? TakeInstallTrigger(string name)
    {
        if (!_installTriggers.Remove(name, out var trigger))
            return null;
        return trigger;
    }

    private (string? Warning, bool PendingRestart, Cimian.Core.Models.InstallTrigger? Trigger) VerifyConvergence(CatalogItem item)
    {
        // OnDemand items never converge by design: CheckStatus reports them as
        // needing action on every call, before any installcheck runs, because
        // they are (re)installed each time they are requested and never recorded
        // as installed. Probing one here always produces the "did not converge"
        // warning and a 24h suppression, so every bootstrap and provisioning
        // helper lights up as a broken pkgsinfo the moment it runs. There is
        // nothing to verify for them.
        //
        // Recurring items are the same case: idempotent maintenance scripts whose
        // installcheck reports work whenever there is any, so a check straight after
        // a run can legitimately still find some (a file in use, a cache refilled).
        // LoopGuard already exempts them; this probe must too.
        if (item.OnDemand || item.Recurring)
            return (null, false, null);

        try
        {
            var status = _statusService.CheckStatus(item, "install", _config.CachePath);
            if (!status.NeedsAction)
                return (null, false, null);

            var trigger = TriggerFrom(status);

            if (RequiresRestart(item) || RequiresLogout(item))
                return (null, true, trigger);

            var hours = _config.LoopReprobeHours > 0 ? _config.LoopReprobeHours : 24;
            var warning = $"Looping install detected: {item.Name} v{item.Version} — installcheck still reported action needed immediately after a successful install; paused for {hours}h";
            return (warning, false, trigger);
        }
        catch
        {
            return (null, false, null);
        }
    }

    /// <summary>
    /// Checks whether a catalog item's RestartAction indicates a reboot is needed.
    /// Matches Munki's restartAction handling: "RequireRestart" and "RecommendRestart" both trigger reboot.
    /// </summary>
    private static bool RequiresRestart(CatalogItem item) => RequiresRestart(item.RestartAction);

    private static bool RequiresRestart(string? restartAction) =>
        restartAction is "RequireRestart" or "RecommendRestart";

    private static bool RequiresLogout(CatalogItem item) => RequiresLogout(item.RestartAction);

    private static bool RequiresLogout(string? restartAction) => restartAction is "RequireLogout";

    /// <summary>
    /// True for any restart_action that would disrupt an active user session
    /// (Require/Recommend × Restart/Logout). Use this for auto-mode deferral
    /// decisions; do NOT use it to drive PerformLogoutAction/PerformRestartAction,
    /// which honour only the stricter Require* variants.
    /// </summary>
    private static bool WouldInterruptUser(CatalogItem item, bool removal = false)
    {
        return item.EffectiveRestartAction(removal) is "RequireRestart" or "RecommendRestart"
            or "RequireLogout" or "RecommendLogout";
    }

    /// <summary>
    /// Triggers a system restart after all install/uninstall operations complete.
    /// In auto/bootstrap mode: schedules a reboot with a 5-minute grace period.
    /// In interactive mode: logs a recommendation only.
    /// </summary>
    private void PerformRestartAction()
    {
        ConsoleLogger.Warn("One or more items require a system restart");
        _sessionLogger?.Log("INFO", "Restart required by installed/removed items");

        if (_auto || _isBootstrap)
        {
            ConsoleLogger.Warn("Scheduling system restart in 5 minutes...");
            _sessionLogger?.Log("INFO", "Scheduling system restart (auto/bootstrap mode)");

            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "shutdown.exe",
                    Arguments = "/r /t 300 /c \"Cimian: System restarting to complete software updates\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                System.Diagnostics.Process.Start(psi);
                ConsoleLogger.Info("System restart scheduled (300 second delay)");
                _sessionLogger?.Log("INFO", "System restart scheduled via shutdown.exe /r /t 300");
            }
            catch (Exception ex)
            {
                ConsoleLogger.Error($"Failed to schedule system restart: {ex.Message}");
            }
        }
        else
        {
            ConsoleLogger.Warn("Restart recommended - please restart your computer to complete updates");
            _sessionLogger?.Log("INFO", "Restart recommended (interactive mode - not forcing)");
            // The user's own run: Managed Software Center offers the restart.
            _statusReporter?.RestartRequired();
        }
    }

    /// <summary>
    /// Forces a user logout after all install/uninstall operations complete.
    /// Matches Munki's RequireLogout behavior.
    /// </summary>
    private void PerformLogoutAction()
    {
        ConsoleLogger.Warn("One or more items require a user logout");
        _sessionLogger?.Log("INFO", "Logout required by installed/removed items");

        if (_auto || _isBootstrap)
        {
            ConsoleLogger.Warn("Signing out users to complete software updates (5 minute warning)...");
            _sessionLogger?.Log("INFO", "Signing out users (auto/bootstrap mode)");

            var result = SessionSignOut.Run(new WtsUserSessions(), Thread.Sleep);
            foreach (var session in result.SignedOut)
            {
                ConsoleLogger.Info($"Signed out {session.User} (session {session.Id})");
            }
            foreach (var session in result.LeftSignedIn)
            {
                ConsoleLogger.Warn($"Sign-out not forced, left signed in: {SessionSignOut.Describe(session)}");
            }
            if (result.LeftSignedIn.Any(s => s.MayBeInUse))
            {
                // Managed Software Center offers the sign-out to whoever is there.
                _statusReporter?.LogoutRequired();
            }
            foreach (var error in result.Errors)
            {
                ConsoleLogger.Error(error);
            }
            if (result.SignedOut.Count == 0 && result.LeftSignedIn.Count == 0 && result.Errors.Count == 0)
            {
                ConsoleLogger.Info("No user session to sign out");
            }
        }
        else
        {
            ConsoleLogger.Warn("Logout recommended - please log out and back in to complete updates");
            _sessionLogger?.Log("INFO", "Logout recommended (interactive mode - not forcing)");
            _statusReporter?.LogoutRequired();
        }
    }

    #endregion

    #region IDisposable

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _statusReporter?.Dispose();
        _sessionLogger?.Dispose();
        _manifestService.Dispose();
        _catalogService.Dispose();
        _downloadService.Dispose();

        GC.SuppressFinalize(this);
    }

    #endregion
}

/// <summary>Outcome of the engine's Self Service removal gate.</summary>
internal enum SelfServeRemovalDecision
{
    Remove,
    NothingToDo,
    Refused,
}
