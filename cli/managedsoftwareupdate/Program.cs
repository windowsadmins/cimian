using CommandLine;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core;
using Cimian.Core.Services;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Cimian.CLI.managedsoftwareupdate;

/// <summary>
/// Main entry point for the managedsoftwareupdate CLI tool
/// Migrated from Go cmd/managedsoftwareupdate/main.go (3,527 LOC)
/// </summary>
public class Program
{
    private const string MutexName = "Global\\CimianManagedSoftwareUpdate_v2";
    private static Mutex? _singleInstanceMutex;

    // Track verbosity level from command line preprocessing
    private static int _verbosityLevel = 0;

    public static async Task<int> Main(string[] args)
    {
        // Handle --version flag early
        if (args.Length == 1 && (args[0] == "--version" || args[0] == "-V"))
        {
            Console.WriteLine(GetVersion());
            return 0;
        }

        // A run as SYSTEM starts this inside a user's session to ask how long it has gone
        // without input. It answers with its exit code and does nothing else.
        if (args.Length == 1 && args[0] == SessionIdle.Argument)
        {
            return SessionIdle.ReportOwn();
        }

        // Enable ANSI console colors
        EnableAnsiConsole();

        // Preprocess args to handle -vvv (multiple v's) or multiple -v flags
        var (processedArgs, verbosityLevel) = PreprocessVerbosity(args);
        _verbosityLevel = verbosityLevel;

        // Parse command line arguments
        var parseResult = Parser.Default.ParseArguments<Options>(processedArgs);
        
        try
        {
            return await parseResult.MapResult(
                async (Options opts) => await RunAsync(opts),
                errors => Task.FromResult(1));
        }
        catch (ConfigurationRefusedException ex)
        {
            ConsoleLogger.Error(ex.Message);
            ConsoleLogger.Error("Stopping: managedsoftwareupdate does not run without a trusted, readable configuration.");
            return 1;
        }
    }

    /// <summary>
    /// Preprocess arguments to handle Go-style verbosity flags.
    /// Supports: -v, -vv, -vvv, -v -v -v, etc.
    /// Returns cleaned args (without -v flags) and the verbosity count.
    /// </summary>
    private static (string[] args, int verbosity) PreprocessVerbosity(string[] args)
    {
        var result = new List<string>();
        int verbosity = 0;

        foreach (var arg in args)
        {
            // Handle combined verbose flags like -vvv
            if (arg.StartsWith("-v") && !arg.StartsWith("--") && !arg.Contains("="))
            {
                // Count consecutive 'v' characters after the dash
                var vCount = arg.Skip(1).TakeWhile(c => c == 'v').Count();
                if (vCount == arg.Length - 1) // All remaining chars are 'v'
                {
                    verbosity += vCount;
                    continue; // Don't add to result
                }
            }
            // Handle --verbose flag
            else if (arg == "--verbose")
            {
                verbosity++;
                continue; // Don't add to result
            }
            
            result.Add(arg);
        }

        return (result.ToArray(), verbosity);
    }

    private static async Task<int> RunAsync(Options options)
    {
        // Re-check ManagedInstalls before anything here reads from it (Config.yaml first).
        // The installer runs the full repair; this shallow pass catches what changed since.
        // It does nothing unless running as SYSTEM or an elevated administrator.
        if (!options.RepairPermissions)
        {
            ManagedInstallsSecurity.Repair(message => ConsoleLogger.Info($"Permissions: {message}"), deep: false);
        }

        // Handle special flags that exit immediately
        if (options.ShowConfig)
        {
            return ShowConfig();
        }

        if (options.SetBootstrapMode)
        {
            StatusService.EnableBootstrapMode();
            Console.WriteLine("[SUCCESS] Bootstrap mode enabled. System will enter bootstrap mode on next boot.");
            return 0;
        }

        if (options.ClearBootstrapMode)
        {
            StatusService.DisableBootstrapMode();
            Console.WriteLine("[SUCCESS] Bootstrap mode disabled.");
            return 0;
        }

        if (options.SetProvisioningMode)
        {
            ProvisioningMode.Enable(CimianPaths.ProvisioningFlagFile, DateTime.UtcNow);
            Console.WriteLine("[SUCCESS] Provisioning mode enabled. install_window is not enforced until this device converges on its final manifest.");
            return 0;
        }

        if (options.ClearProvisioningMode)
        {
            ProvisioningMode.Clear(CimianPaths.ProvisioningFlagFile);
            Console.WriteLine("[SUCCESS] Provisioning mode disabled.");
            return 0;
        }

        if (options.CacheStatus)
        {
            return WithCacheAccess(ShowCacheStatus);
        }

        if (options.ValidateCache)
        {
            return WithCacheAccess(ValidateCache);
        }

        if (options.CleanCache)
        {
            return WithCacheAccess(CleanCache);
        }

        // Handle loop guard flags
        if (!string.IsNullOrEmpty(options.ClearLoop))
        {
            return ClearLoop(options.ClearLoop);
        }

        if (options.LoopStatus)
        {
            return ShowLoopStatus();
        }

        if (options.SelfUpdateStatus)
        {
            return ShowSelfUpdateStatus();
        }

        if (options.PerformSelfUpdate)
        {
            return PerformSelfUpdate();
        }

        if (options.CheckSelfUpdate)
        {
            return CheckSelfUpdate();
        }

        if (options.ClearSelfUpdate)
        {
            return ClearSelfUpdate();
        }

        if (options.RestartService)
        {
            return RestartCimianWatcherService();
        }

        if (options.SelfCheck)
        {
            return SelfCheck();
        }

        if (options.RepairPermissions)
        {
            return RepairPermissions();
        }

        // As in Munki: a quiet run still logs, but prints nothing to stdout, whatever -v
        // says. Errors still go to stderr. The flags above exist to print an
        // answer, so --quiet does not apply to them.
        if (options.Quiet)
        {
            Console.SetOut(TextWriter.Null);
        }

        // Handle preflight-only: run preflight and exit
        if (options.PreflightOnly)
        {
            return await RunPreflightOnlyAsync(options);
        }

        // Handle postflight-only: run postflight and exit
        if (options.PostflightOnly)
        {
            return await RunPostflightOnlyAsync(options);
        }

        // Check for single instance
        if (!TryAcquireSingleInstance())
        {
            // If checkonly, provide interactive options
            if (options.CheckOnly && !options.Quiet)
            {
                var action = HandleCheckOnlyConflict();
                if (action == "exit")
                {
                    return 1;
                }
                // action == "retry" - try to acquire mutex again
                if (!TryAcquireSingleInstance())
                {
                    Console.Error.WriteLine("Failed to acquire single instance after retry. Exiting.");
                    return 1;
                }
            }
            else
            {
                Console.Error.WriteLine("Another instance of managedsoftwareupdate is running. Exiting.");
                return 1;
            }
        }

        try
        {
            // Load configuration
            var configService = new ConfigurationService();
            var config = configService.LoadConfig(options.ConfigPath ?? CimianConfig.ConfigPath);

            // Apply verbosity from command line (use preprocessed _verbosityLevel)
            var effectiveVerbosity = _verbosityLevel > 0 ? _verbosityLevel : (options.Verbose ? 1 : 0);
            ConfigurationService.ApplyCommandLineVerbosity(config, effectiveVerbosity);

            // Create and run update engine
            using var engine = new UpdateEngine(config, options.ConfigPath);

            var result = await engine.RunAsync(
                checkOnly: options.CheckOnly,
                installOnly: options.InstallOnly,
                auto: options.Auto,
                bootstrap: options.Bootstrap,
                verbosity: effectiveVerbosity,
                manifestTarget: options.ManifestTarget,
                localManifest: options.LocalOnlyManifest,
                skipPreflight: options.NoPreflight,
                skipPostflight: options.NoPostflight,
                showStatus: options.ShowStatus,
                statusPort: options.StatusPort,
                itemFilter: options.Items);

            return result;
        }
        finally
        {
            // Delete the client certificate's machine key before another run can start.
            SharedClientCertificate.Release();
            ReleaseSingleInstance();
        }
    }

    private static int ShowConfig()
    {
        var configService = new ConfigurationService();
        var config = configService.LoadConfig();

        Console.WriteLine($"Configuration file location: {CimianConfig.ConfigPath}");
        Console.WriteLine();
        Console.WriteLine("Current configuration:");
        Console.WriteLine($"  SoftwareRepoURL: {config.SoftwareRepoURL}");
        Console.WriteLine($"  RepoFormat: {config.DescribeRepoFormat()}");
        Console.WriteLine($"  ClientIdentifier: {config.ClientIdentifier}");
        Console.WriteLine($"  CachePath: {config.CachePath}");
        Console.WriteLine($"  CatalogsPath: {config.CatalogsPath}");
        Console.WriteLine($"  ManifestsPath: {config.ManifestsPath}");
        Console.WriteLine($"  Catalogs: [{string.Join(", ", config.Catalogs)}]");
        Console.WriteLine($"  LogLevel: {config.LogLevel}");
        Console.WriteLine($"  Verbose: {config.Verbose}");
        Console.WriteLine($"  Debug: {config.Debug}");
        Console.WriteLine($"  CheckOnly: {config.CheckOnly}");
        Console.WriteLine($"  InstallerTimeout: {config.InstallerTimeout}s");
        Console.WriteLine($"  NoPreflight: {config.NoPreflight}");
        Console.WriteLine($"  NoPostflight: {config.NoPostflight}");
        Console.WriteLine($"  PreflightFailureAction: {config.PreflightFailureAction}");
        Console.WriteLine($"  LocalOnlyManifest: {config.LocalOnlyManifest ?? "(not set)"}");
        Console.WriteLine($"  LoopGuardEnabled: {config.LoopGuardEnabled}");
        Console.WriteLine($"  AuthUser: {(string.IsNullOrEmpty(config.AuthUser) ? "(not set)" : "***")}");
        Console.WriteLine($"  AuthToken: {(string.IsNullOrEmpty(config.AuthToken) ? "(not set)" : "***")}");
        Console.WriteLine($"  AdditionalHttpHeaders: {DescribeAdditionalHttpHeaders(config.AdditionalHttpHeaders)}");
        Console.WriteLine($"  AdditionalHttpHeadersHttpsOnly: {config.AdditionalHttpHeadersHttpsOnly}");

        if (configService.LastLoadSources.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Set in the registry (HKLM\\{SettingsLayers.PolicyRegistryPath} or HKLM\\{SettingsLayers.MachineSettingsRegistryPath}):");
            foreach (var (name, source) in configService.LastLoadSources.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {name}: {source}");
            }
        }

        return 0;
    }

    /// <summary>
    /// The AdditionalHttpHeaders setting as --show-config prints it: the header names, each
    /// with its value masked, because a value can be a secret, like AuthToken above. An entry
    /// that is not "Name: value" is shown by its position so the file can be corrected.
    /// </summary>
    internal static string DescribeAdditionalHttpHeaders(IReadOnlyList<string>? entries)
    {
        if (entries is null || entries.Count == 0)
            return "(not set)";

        var parts = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            parts.Add(CimianHttpClientFactory.TrySplitHeader(entries[i], out var name, out _)
                ? $"{name}: ***"
                : $"(entry {i + 1}: not \"Name: value\")");
        }
        return string.Join(", ", parts);
    }

    private static async Task<int> RunPreflightOnlyAsync(Options options)
    {
        var configService = new ConfigurationService();
        var config = configService.LoadConfig(options.ConfigPath ?? CimianConfig.ConfigPath);

        // Apply verbosity
        var effectiveVerbosity = _verbosityLevel > 0 ? _verbosityLevel : (options.Verbose ? 1 : 0);
        if (effectiveVerbosity >= 1)
        {
            config.Verbose = true;
            config.LogLevel = "INFO";
        }

        var scriptService = new ScriptService();
        var (success, output) = await scriptService.RunPreflightAsync(CancellationToken.None);

        // Print preflight output
        if (!string.IsNullOrWhiteSpace(output))
        {
            Console.WriteLine(output);
        }

        if (success)
        {
            ConsoleLogger.Success("Preflight completed successfully");
            return 0;
        }
        else
        {
            ConsoleLogger.Error("Preflight script failed");
            return 1;
        }
    }

    private static async Task<int> RunPostflightOnlyAsync(Options options)
    {
        var configService = new ConfigurationService();
        var config = configService.LoadConfig(options.ConfigPath ?? CimianConfig.ConfigPath);

        // Apply verbosity
        var effectiveVerbosity = _verbosityLevel > 0 ? _verbosityLevel : (options.Verbose ? 1 : 0);
        if (effectiveVerbosity >= 1)
        {
            config.Verbose = true;
            config.LogLevel = "INFO";
        }

        var scriptService = new ScriptService();
        var (success, output) = await scriptService.RunPostflightAsync(CancellationToken.None);

        // Print postflight output
        if (!string.IsNullOrWhiteSpace(output))
        {
            Console.WriteLine(output);
        }

        if (success)
        {
            ConsoleLogger.Success("Postflight completed successfully");
            return 0;
        }
        else
        {
            ConsoleLogger.Error("Postflight script failed");
            return 1;
        }
    }

    /// <summary>
    /// Cache\ is open only to SYSTEM and Administrators. Say so plainly rather than
    /// failing with a stack trace when someone runs a cache command without elevation.
    /// </summary>
    private static int WithCacheAccess(Func<int> command)
    {
        try
        {
            return command();
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine("The download cache is readable only by SYSTEM and administrators. Run this from an elevated prompt.");
            return 1;
        }
    }

    private static int ShowCacheStatus()
    {
        var configService = new ConfigurationService();
        var config = configService.LoadConfig();
        using var downloadService = new DownloadService(config);

        var (fileCount, totalSize, corruptCount) = downloadService.GetCacheStatus();

        // Get oldest file info
        var oldestFileAge = GetOldestFileAge(config.CachePath);

        Console.WriteLine("Cimian Cache Status");
        Console.WriteLine("═══════════════════════");
        Console.WriteLine($"Cache Path: {config.CachePath}");
        Console.WriteLine($"Total Files: {fileCount}");
        Console.WriteLine($"Total Size: {totalSize / (1024.0 * 1024.0 * 1024.0):F2} GB");
        Console.WriteLine($"Oldest File: {FormatTimeAgo(oldestFileAge)}");

        if (corruptCount > 0)
        {
            ConsoleLogger.Warn($"Corrupt Files: {corruptCount} (0-byte files detected)");
            ConsoleLogger.Info("Run with --validate-cache to clean up corrupt files");
        }
        else
        {
            Console.WriteLine("No corruption detected");
        }

        // Cache configuration section (matches Go output)
        Console.WriteLine();
        Console.WriteLine("Cache Configuration:");
        Console.WriteLine($"  Retention: {config.CacheRetentionDays} days");

        return 0;
    }

    private static TimeSpan GetOldestFileAge(string cachePath)
    {
        if (!Directory.Exists(cachePath))
            return TimeSpan.Zero;

        try
        {
            var oldestFile = Directory.EnumerateFiles(cachePath, "*", SearchOption.AllDirectories)
                .Select(f => new FileInfo(f))
                .OrderBy(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (oldestFile == null)
                return TimeSpan.Zero;

            return DateTime.UtcNow - oldestFile.LastWriteTimeUtc;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    private static string FormatTimeAgo(TimeSpan age)
    {
        if (age == TimeSpan.Zero)
            return "0s ago";

        if (age.TotalDays >= 1)
            return $"{(int)age.TotalDays}d ago";
        if (age.TotalHours >= 1)
            return $"{(int)age.TotalHours}h ago";
        if (age.TotalMinutes >= 1)
            return $"{(int)age.TotalMinutes}m ago";
        return $"{(int)age.TotalSeconds}s ago";
    }

    private static int ValidateCache()
    {
        Console.WriteLine("Validating cache integrity...");

        var configService = new ConfigurationService();
        var config = configService.LoadConfig();
        using var downloadService = new DownloadService(config);

        downloadService.ValidateAndCleanCache();

        Console.WriteLine("Cache validation completed successfully");
        return 0;
    }

    private static int ShowSelfUpdateStatus()
    {
        Console.WriteLine("Cimian Self-Update Status");
        Console.WriteLine("════════════════════════════");

        var (pending, metadata, error) = SelfUpdateService.GetSelfUpdateStatus();
        
        if (error != null)
        {
            ConsoleLogger.Error($"Error checking self-update status: {error}");
            return 1;
        }
        
        if (pending && metadata != null)
        {
            Console.WriteLine("[STATUS]: Self-update pending");
            Console.WriteLine();
            Console.WriteLine($"   Item: {metadata.Item}");
            Console.WriteLine($"   Version: {metadata.Version}");
            Console.WriteLine($"   Installer: {metadata.InstallerType}");
            Console.WriteLine($"   Scheduled: {metadata.ScheduledAt}");
            Console.WriteLine();
            ConsoleLogger.Info("To trigger the update:");
            Console.WriteLine("   managedsoftwareupdate --restart-service");
        }
        else
        {
            Console.WriteLine("[STATUS]: No self-update pending");
            Console.WriteLine("Cimian is up to date");
        }

        return 0;
    }

    private static int PerformSelfUpdate()
    {
        // Use the SelfUpdateService to perform the actual update
        return SelfUpdateService.PerformSelfUpdate() ? 0 : 1;
    }

    private static int CleanCache()
    {
        Console.WriteLine("Cleaning Cimian Cache");
        Console.WriteLine("════════════════════════════");

        // Clean the cache the client actually downloads into: the configured CachePath,
        // after LoadConfig has constrained it (anything unsafe falls back to
        // %ProgramData%\ManagedInstalls\Cache), so this never deletes outside a cache.
        var config = new ConfigurationService().LoadConfig();
        Console.WriteLine($"Cache Path: {config.CachePath}");
        return CleanCacheDirectory(config.CachePath);
    }

    /// <summary>
    /// Deletes everything under <paramref name="cacheDir"/> and removes the directories
    /// left empty behind it. Takes the directory as a parameter so the behaviour can be
    /// exercised against a temporary tree.
    /// </summary>
    internal static int CleanCacheDirectory(string cacheDir)
    {
        if (!Directory.Exists(cacheDir))
        {
            Console.WriteLine("Cache directory does not exist. Nothing to clean.");
            return 0;
        }

        try
        {
            var files = Directory.GetFiles(cacheDir, "*", SearchOption.AllDirectories);
            var totalSize = files.Sum(f => new FileInfo(f).Length);

            Console.WriteLine($"Found {files.Length} cached files ({totalSize / 1024 / 1024:N0} MB)");

            foreach (var file in files)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex)
                {
                    ConsoleLogger.Warn($"Could not delete {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            // Clean empty directories
            foreach (var dir in Directory.GetDirectories(cacheDir, "*", SearchOption.AllDirectories).Reverse())
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch { /* Ignore directory cleanup errors */ }
            }

            ConsoleLogger.Success("Cache cleaned successfully");
            return 0;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Failed to clean cache: {ex.Message}");
            return 1;
        }
    }

    private static int CheckSelfUpdate()
    {
        Console.WriteLine("Checking for Cimian Self-Update");
        Console.WriteLine("════════════════════════════════");

        var (pending, metadata, error) = SelfUpdateService.GetSelfUpdateStatus();

        if (error != null)
        {
            ConsoleLogger.Error($"Error: {error}");
            return 1;
        }

        if (pending && metadata != null)
        {
            Console.WriteLine();
            ConsoleLogger.Info($"Update available: {metadata.Item} v{metadata.Version}");
            Console.WriteLine($"   Scheduled: {metadata.ScheduledAt}");
            Console.WriteLine();
            Console.WriteLine("Run with --restart-service to apply the update.");
            return 0;
        }

        Console.WriteLine("No updates pending. Cimian is up to date.");
        return 0;
    }

    private static int ClearSelfUpdate()
    {
        Console.WriteLine("Clearing Pending Self-Update");
        Console.WriteLine("════════════════════════════════");

        var (pending, metadata, _) = SelfUpdateService.GetSelfUpdateStatus();

        if (!pending || metadata == null)
        {
            Console.WriteLine("No pending self-update to clear.");
            return 0;
        }

        if (SelfUpdateService.ClearSelfUpdateFlag())
        {
            ConsoleLogger.Success($"Cleared pending update: {metadata.Item} v{metadata.Version}");
            return 0;
        }

        ConsoleLogger.Error("Failed to clear self-update flag");
        return 1;
    }

    private static int RestartCimianWatcherService()
    {
        Console.WriteLine("Restarting Cimian Watcher Service");
        Console.WriteLine("══════════════════════════════════");

        const string serviceName = "CimianWatcher";

        try
        {
            // Stop the service
            Console.WriteLine($"Stopping {serviceName}...");
            var stopProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"stop {serviceName}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });

            stopProcess?.WaitForExit(30000);

            // Wait for service to stop
            Thread.Sleep(2000);

            // Start the service
            Console.WriteLine($"Starting {serviceName}...");
            var startProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"start {serviceName}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });

            startProcess?.WaitForExit(30000);

            if (startProcess?.ExitCode == 0)
            {
                ConsoleLogger.Success($"{serviceName} restarted successfully");
                Console.WriteLine();
                Console.WriteLine("Note: If a self-update was pending, it will be applied now.");
                return 0;
            }
            else
            {
                ConsoleLogger.Error($"Failed to start {serviceName}");
                return 1;
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Error restarting service: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// --repair-permissions: run by the installer on every install and upgrade, as SYSTEM or
    /// an elevated administrator. Walks all of ManagedInstalls and any CachePath outside it;
    /// see ManagedInstallsSecurity. Exits 1 when something security-critical could not be
    /// secured.
    /// </summary>
    private static int RepairPermissions()
    {
        var ok = ManagedInstallsSecurity.Repair(Console.WriteLine, deep: true);
        Console.WriteLine(ok
            ? "[repair-permissions] ManagedInstalls permissions are in place"
            : "[repair-permissions] ManagedInstalls could not be secured; see the ERROR lines above and the Application event log (source Cimian)");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Watchdog entry point. Verifies the Cimian install hasn't drifted off the
    /// box (e.g. a partial Cimian uninstall, a registry-cleaner sweep) and drops
    /// a structured marker that ReportMate's status collector can surface as a
    /// cimian_missing event. Called by the Watchdog scheduled task (~every 4h)
    /// registered alongside the hourly task in build/msi/install-tasks.ps1.
    ///
    /// Exit codes:
    ///   0 = healthy
    ///   2 = drift detected (one or more critical binaries missing); marker written
    ///   3 = unexpected error during check
    /// </summary>
    private static int SelfCheck()
    {
        try
        {
            // Resolve install + state roots through CimianPaths so the check
            // honors group-policy relocations of ProgramFiles / ProgramData
            // instead of falsely reporting drift on hosts where C:\ isn't the
            // installed drive.
            var installDir = CimianPaths.CimianInstallDir;
            var required = new[]
            {
                "managedsoftwareupdate.exe",
                "cimitrigger.exe",
                "cimiwatcher.exe",
            };
            var missing = required
                .Where(f => !File.Exists(Path.Combine(installDir, f)))
                .ToList();

            // Status file lives next to the rest of Cimian's state so the
            // ReportMate runner already scans it. Emitted as compact JSON
            // (single line) — tail-based collectors can grep without re-parsing
            // pretty-printed output, and structured collectors deserialize the
            // same payload regardless.
            var statusDir = CimianPaths.ManagedInstallsRoot;
            try { Directory.CreateDirectory(statusDir); } catch { }
            var statusPath = Path.Combine(statusDir, "cimian_selfcheck.json");
            var record = new
            {
                timestamp = DateTimeOffset.UtcNow.ToString("O"),
                machine = Environment.MachineName,
                installDir,
                requiredBinaries = required,
                missingBinaries = missing,
                healthy = missing.Count == 0,
                cimianVersion = GetVersion(),
            };
            var json = System.Text.Json.JsonSerializer.Serialize(
                record, new System.Text.Json.JsonSerializerOptions { WriteIndented = false });
            try
            {
                File.WriteAllText(statusPath, json);
            }
            catch (Exception ex)
            {
                // If we can't drop the marker the scheduled task would silently
                // stop updating it and ReportMate would never know — surface as
                // exit 3 (internal error) so the Task Scheduler "Last Run
                // Result" column lights up and an operator notices.
                Console.Error.WriteLine($"[self-check] failed to write {statusPath}: {ex.Message}");
                return 3;
            }

            if (missing.Count == 0)
            {
                Console.WriteLine($"[self-check] healthy — all {required.Length} required binaries present in {installDir}");
                return 0;
            }

            Console.Error.WriteLine($"[self-check] DRIFT — {missing.Count} required binar{(missing.Count == 1 ? "y" : "ies")} missing from {installDir}:");
            foreach (var m in missing) Console.Error.WriteLine($"  - {m}");
            Console.Error.WriteLine($"[self-check] marker written: {statusPath}");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[self-check] unexpected error: {ex.Message}");
            return 3;
        }
    }

    /// <summary>
    /// Handles conflict when --checkonly is used but another instance is running.
    /// Matches Go: handleCheckOnlyConflict()
    /// </summary>
    private static string HandleCheckOnlyConflict()
    {
        Console.Error.WriteLine("\nAnother managedsoftwareupdate process is currently running.\n");

        // Try to determine what the running process is doing
        var runningProcessInfo = GetRunningProcessInfo();
        if (!string.IsNullOrEmpty(runningProcessInfo))
        {
            Console.Error.WriteLine($"Current process status: {runningProcessInfo}\n");
        }

        Console.Error.WriteLine("Options:");
        Console.Error.WriteLine("  [K] Kill the existing process and continue with --checkonly");
        Console.Error.WriteLine("  [W] Wait for the existing process to complete");
        Console.Error.WriteLine("  [Q] Quit (default)\n");
        Console.Error.Write("Choice [k/w/q]: ");

        var choice = Console.ReadLine()?.ToLower().Trim() ?? "";

        switch (choice)
        {
            case "k":
            case "kill":
                Console.Error.WriteLine("\nAttempting to terminate existing process...");
                if (!KillExistingProcess())
                {
                    Console.Error.WriteLine("ERROR: Failed to kill existing process.");
                    Console.Error.WriteLine("The existing process may be in a critical state. Exiting.");
                    return "exit";
                }
                Console.Error.WriteLine("Existing process terminated. Continuing with --checkonly...\n");
                Thread.Sleep(500); // Give system time to release mutex
                return "retry";

            case "w":
            case "wait":
                Console.Error.WriteLine("\nWaiting for existing process to complete...");
                WaitForProcessCompletion();
                Console.Error.WriteLine("Process completed. Continuing with --checkonly...\n");
                return "retry";

            case "q":
            case "quit":
            case "":
                Console.Error.WriteLine("\nExiting. The existing process will continue running.");
                return "exit";

            default:
                Console.Error.WriteLine("\nInvalid choice. Exiting.");
                return "exit";
        }
    }

    /// <summary>
    /// Gets information about the running managedsoftwareupdate process.
    /// Matches Go: getRunningProcessInfo()
    /// </summary>
    private static string GetRunningProcessInfo()
    {
        try
        {
            var currentPid = Environment.ProcessId;
            var processes = Process.GetProcessesByName("managedsoftwareupdate");
            
            foreach (var proc in processes)
            {
                if (proc.Id == currentPid) continue;
                
                try
                {
                    var cmdLine = GetProcessCommandLine(proc.Id);
                    
                    if (string.IsNullOrEmpty(cmdLine))
                        return "Unable to determine process status";
                    
                    if (cmdLine.Contains("--checkonly"))
                        return "Running check-only operation (safe to terminate)";
                    else if (cmdLine.Contains("--show-config") || cmdLine.Contains("--version"))
                        return "Running information display (safe to terminate)";
                    else if (cmdLine.Contains("--auto"))
                        return "WARNING: Running automatic installation (RISKY to terminate)";
                    else if (cmdLine.Contains("--installonly"))
                        return "WARNING: Running install-only operation (RISKY to terminate)";
                    else
                        return "WARNING: Running software management operation (POTENTIALLY RISKY to terminate)";
                }
                catch
                {
                    return "Unable to determine process status";
                }
            }

            return "Process no longer running";
        }
        catch
        {
            return "Unable to determine process status";
        }
    }

    /// <summary>
    /// Gets the command line of a process by PID using WMI.
    /// </summary>
    private static string? GetProcessCommandLine(int pid)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.AddScript($"Get-WmiObject Win32_Process -Filter \"ProcessId = {pid}\" | Select-Object -ExpandProperty CommandLine");
            var result = ps.Invoke();
            return result.FirstOrDefault()?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Kills existing managedsoftwareupdate processes.
    /// Matches Go: killExistingProcess()
    /// </summary>
    private static bool KillExistingProcess()
    {
        try
        {
            var currentPid = Environment.ProcessId;
            var processes = Process.GetProcessesByName("managedsoftwareupdate");

            foreach (var proc in processes)
            {
                if (proc.Id == currentPid) continue;
                
                try
                {
                    proc.Kill(true); // Kill entire process tree
                    proc.WaitForExit(5000);
                }
                catch
                {
                    // Continue trying to kill other instances
                }
            }
            
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Waits for existing managedsoftwareupdate processes to complete.
    /// Matches Go: waitForProcessCompletion()
    /// </summary>
    private static void WaitForProcessCompletion()
    {
        var currentPid = Environment.ProcessId;
        Console.Error.Write("Monitoring process completion");

        while (true)
        {
            var processes = Process.GetProcessesByName("managedsoftwareupdate")
                .Where(p => p.Id != currentPid)
                .ToList();

            if (processes.Count == 0)
                break;

            Console.Error.Write(".");
            Thread.Sleep(2000);
        }

        Console.Error.WriteLine();
    }

    private static bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new Mutex(true, MutexName, out var createdNew);
            return createdNew;
        }
        catch
        {
            return false;
        }
    }

    private static void ReleaseSingleInstance()
    {
        // Note: In async code, the continuation may run on a different thread than the one
        // that acquired the mutex. ReleaseMutex() is thread-affine and will throw
        // ApplicationException if called from a different thread.
        // 
        // Disposing the mutex is sufficient to release the kernel handle - we don't need
        // to explicitly call ReleaseMutex(). The OS will clean up when the handle is closed.
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Expected when async continuation runs on different thread - ignore
        }
        
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }

    private static void EnableAnsiConsole()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        try
        {
            // Enable UTF-8 output for proper Unicode character rendering
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.InputEncoding = System.Text.Encoding.UTF8;
            
            var handle = GetStdHandle(-11); // STD_OUTPUT_HANDLE
            if (handle != IntPtr.Zero && GetConsoleMode(handle, out var mode))
            {
                mode |= 0x0004; // ENABLE_VIRTUAL_TERMINAL_PROCESSING
                SetConsoleMode(handle, mode);
            }
        }
        catch
        {
            // Ignore - ANSI support is optional
        }
    }

    #region Loop Guard CLI

    private static int ClearLoop(string target)
    {
        var loopGuard = new LoopGuard();

        if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
        {
            var count = loopGuard.ClearAll();
            Console.WriteLine($"[SUCCESS] Cleared loop suppression for {count} package(s).");
            return 0;
        }

        if (loopGuard.ClearLoop(target))
        {
            Console.WriteLine($"[SUCCESS] Cleared loop suppression for '{target}'.");
            return 0;
        }

        Console.WriteLine($"[INFO] No loop suppression found for '{target}'.");
        return 0;
    }

    private static int ShowLoopStatus()
    {
        var loopGuard = new LoopGuard();
        var suppressed = loopGuard.GetSuppressedPackages();

        if (suppressed.Count == 0)
        {
            Console.WriteLine("No packages are currently suppressed by loop guard.");
            return 0;
        }

        Console.WriteLine($"{suppressed.Count} package(s) currently suppressed:");
        Console.WriteLine();

        foreach (var (name, reason, until) in suppressed)
        {
            // Show full diagnostic info including cache analysis
            Console.WriteLine(loopGuard.GetDiagnosticInfo(name));
            Console.WriteLine();
        }

        Console.WriteLine("Clear with: managedsoftwareupdate --clear-loop <name> or --clear-loop all");
        return 0;
    }

    #endregion

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    private static string GetVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informationalVersion))
        {
            var plusIndex = informationalVersion.IndexOf('+');
            if (plusIndex >= 0)
            {
                return informationalVersion[..plusIndex];
            }
            return informationalVersion;
        }
        
        var fileVersion = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (!string.IsNullOrEmpty(fileVersion))
        {
            return fileVersion;
        }
        
        var version = assembly.GetName().Version;
        return version?.ToString() ?? "UNKNOWN";
    }
}

/// <summary>
/// Command line options for managedsoftwareupdate
/// Maintains compatibility with original Go implementation
/// </summary>
public class Options
{
    // Run mode flags
    [Option('a', "auto", Required = false, HelpText = "Perform automatic updates")]
    public bool Auto { get; set; }

    [Option('c', "checkonly", Required = false, HelpText = "Check for updates, but don't install them")]
    public bool CheckOnly { get; set; }

    [Option('i', "installonly", Required = false, HelpText = "Install pending updates without checking for new ones")]
    public bool InstallOnly { get; set; }

    // Bootstrap mode flags
    [Option("set-bootstrap-mode", Required = false, HelpText = "Enable bootstrap mode for next boot")]
    public bool SetBootstrapMode { get; set; }

    [Option("clear-bootstrap-mode", Required = false, HelpText = "Disable bootstrap mode")]
    public bool ClearBootstrapMode { get; set; }

    [Option("set-provisioning-mode", Required = false, HelpText = "Ignore install_window until this device converges on its final manifest (expires after 7 days)")]
    public bool SetProvisioningMode { get; set; }

    [Option("clear-provisioning-mode", Required = false, HelpText = "Enforce install_window again")]
    public bool ClearProvisioningMode { get; set; }

    [Option('b', "bootstrap", Required = false, HelpText = "Run in bootstrap mode (for service startup)")]
    public bool Bootstrap { get; set; }

    // Self-update flags
    [Option("clear-selfupdate", Required = false, HelpText = "Clear pending self-update flag")]
    public bool ClearSelfUpdate { get; set; }

    [Option("check-selfupdate", Required = false, HelpText = "Check if self-update is pending")]
    public bool CheckSelfUpdate { get; set; }

    [Option("perform-selfupdate", Required = false, HelpText = "Perform pending self-update (internal use)")]
    public bool PerformSelfUpdate { get; set; }

    [Option("selfupdate-status", Required = false, HelpText = "Show self-update status and exit")]
    public bool SelfUpdateStatus { get; set; }

    [Option("restart-service", Required = false, HelpText = "Restart CimianWatcher service and exit")]
    public bool RestartService { get; set; }

    [Option("self-check", Required = false, HelpText = "Verify Cimian installation health and exit (used by the Watchdog scheduled task)")]
    public bool SelfCheck { get; set; }

    [Option("repair-permissions", Required = false, HelpText = "Reset the permissions on ManagedInstalls and exit (run by the installer)")]
    public bool RepairPermissions { get; set; }

    // Cache management flags
    [Option("validate-cache", Required = false, HelpText = "Validate cache integrity and remove corrupt files")]
    public bool ValidateCache { get; set; }

    [Option("cache-status", Required = false, HelpText = "Show cache status and statistics")]
    public bool CacheStatus { get; set; }

    [Option("clean-cache", Required = false, HelpText = "Perform comprehensive cache cleanup and exit")]
    public bool CleanCache { get; set; }

    // Loop guard flags
    [Option("clear-loop", Required = false, HelpText = "Clear install loop suppression for a package (use 'all' to clear all)")]
    public string? ClearLoop { get; set; }

    [Option("loop-status", Required = false, HelpText = "Show install loop suppression status and exit")]
    public bool LoopStatus { get; set; }

    // Script control flags
    [Option("no-preflight", Required = false, HelpText = "Skip preflight script execution")]
    public bool NoPreflight { get; set; }

    [Option("no-postflight", Required = false, HelpText = "Skip postflight script execution")]
    public bool NoPostflight { get; set; }

    [Option("preflight-only", Required = false, HelpText = "Run only the preflight script and exit")]
    public bool PreflightOnly { get; set; }

    [Option("postflight-only", Required = false, HelpText = "Run only the postflight script and exit")]
    public bool PostflightOnly { get; set; }

    // Manifest options
    [Option("local-only-manifest", Required = false, HelpText = "Use specified local manifest file instead of server manifest")]
    public string? LocalOnlyManifest { get; set; }

    [Option('m', "manifest", Required = false, HelpText = "Process only the specified manifest from server")]
    public string? ManifestTarget { get; set; }

    // Item filter options
    [Option("item", Required = false, HelpText = "Process only the specified item(s)")]
    public IEnumerable<string>? Items { get; set; }

    // Display options
    [Option("show-config", Required = false, HelpText = "Display the current configuration and exit")]
    public bool ShowConfig { get; set; }

    [Option("show-status", Required = false, HelpText = "Show status window during operations")]
    public bool ShowStatus { get; set; }

    [Option("status-port", Required = false, Default = 19847,
        HelpText = "TCP port of the GUI status listener (default 19847 = login window). Managed Software Center passes its own port so the two listeners never collide.")]
    public int StatusPort { get; set; } = 19847;

    // Verbosity options (note: -v, -vv, -vvv handled by preprocessing)
    // Keep the Option for help text purposes but it won't be used for parsing
    [Option('q', "quiet", Required = false, HelpText = "Log, but print nothing to standard output. Overrides -v.")]
    public bool Quiet { get; set; }

    // Legacy: kept for compatibility but verbosity now handled via preprocessing
    [Value(999, Hidden = true)] // Hidden from help, won't match anything
    public bool Verbose { get; set; }

    // Configuration paths
    [Option("config", Required = false, HelpText = "Path to configuration file")]
    public string? ConfigPath { get; set; }

    // Version flag handled separately in Main
    [Option('V', "version", Required = false, HelpText = "Print the version and exit")]
    public bool Version { get; set; }
}
