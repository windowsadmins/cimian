using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Cimian.Core.Services;

/// <summary>
/// Manages Cimian self-update operations safely.
/// </summary>
public static class SelfUpdateService
{
    private static readonly string SelfUpdateFlagFile = CimianPaths.SelfUpdateFlagFile;
    private static readonly string SelfUpdateBackupDir = CimianPaths.SelfUpdateBackupDir;
    private static readonly string CimianInstallDir = CimianPaths.CimianInstallDir;

    // Downloads never write here, and it inherits ManagedInstalls' administrators-only write.
    private static readonly string SelfUpdateStagingDir =
        Path.Combine(CimianPaths.ManagedInstallsRoot, "SelfUpdateStaging");

    /// <summary>
    /// Metadata parsed from the self-update flag file
    /// </summary>
    public class SelfUpdateMetadata
    {
        public string Item { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string InstallerType { get; set; } = string.Empty;
        public string LocalFile { get; set; } = string.Empty;
        public string ScheduledAt { get; set; } = string.Empty;
    }

    /// <summary>
    /// Checks if a self-update is pending
    /// </summary>
    public static bool IsSelfUpdatePending()
    {
        return File.Exists(SelfUpdateFlagFile);
    }

    /// <summary>
    /// Gets the self-update status and metadata
    /// </summary>
    public static (bool pending, SelfUpdateMetadata? metadata, string? error) GetSelfUpdateStatus()
    {
        if (!IsSelfUpdatePending())
        {
            return (false, null, null);
        }

        try
        {
            var flagData = File.ReadAllText(SelfUpdateFlagFile);
            var metadata = ParseMetadata(flagData);
            return (true, metadata, null);
        }
        catch (Exception ex)
        {
            return (false, null, $"Failed to read self-update flag file: {ex.Message}");
        }
    }

    /// <summary>
    /// True when only SYSTEM or an administrator could have written the self-update flag
    /// and the installer it names. The watcher runs that installer as SYSTEM, and before
    /// ManagedInstalls was locked down any user could create the flag.
    /// </summary>
    internal static bool IsTrustedRequest(string flagFile, string installerPath, out string? reason)
    {
        if (!ManagedInstallsSecurity.IsSafeToExecute(flagFile, out reason))
        {
            reason = $"self-update flag: {reason}";
            return false;
        }
        if (!ManagedInstallsSecurity.IsSafeToExecute(installerPath, out reason))
        {
            reason = $"installer: {reason}";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Deletes a package that failed its signature check, and the pending flag when it names
    /// that file, so nothing installs it later.
    /// </summary>
    public static void DiscardRejected(string localFile) => DiscardRejected(SelfUpdateFlagFile, localFile);

    internal static void DiscardRejected(string flagFile, string localFile)
    {
        try
        {
            if (File.Exists(flagFile)
                && string.Equals(ParseMetadata(File.ReadAllText(flagFile)).LocalFile, localFile, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(flagFile);
            }
            File.Delete(localFile);
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Failed to discard the rejected self-update {localFile}: {ex.Message}");
        }
    }

    /// <summary>
    /// The file to hand to the installer, checked at the moment of use. Where a signature is
    /// required, a .pkg is first copied where downloads cannot overwrite it, and the copy is
    /// what is verified and run. Null means the package was refused and discarded.
    /// </summary>
    internal static string? PrepareInstaller(
        string flagFile,
        SelfUpdateMetadata metadata,
        PkgSignatureSettings settings,
        string stagingDir,
        Func<string, string?> untrustedStaging,
        Action<string> log,
        X509Certificate2Collection? trustedRoots = null)
    {
        var isPkg = metadata.InstallerType.Equals("pkg", StringComparison.OrdinalIgnoreCase)
            || metadata.LocalFile.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase);
        if (!isPkg || !settings.PkgRequireSignature)
        {
            return metadata.LocalFile;
        }

        string problem;
        try
        {
            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, recursive: true);
            }
            Directory.CreateDirectory(stagingDir);

            var staged = Path.Combine(stagingDir, Path.GetFileName(metadata.LocalFile));
            // Verify treats a null list as "do not check the signer", so none may reach it.
            var reason = settings.PkgAllowedSigners is not { Count: > 0 }
                ? "PkgAllowedSigners names no signer"
                : untrustedStaging(stagingDir);
            if (reason == null)
            {
                File.Copy(metadata.LocalFile, staged);
                var (valid, details) = PkgSignatureVerifier.Verify(staged, settings.PkgAllowedSigners, trustedRoots);
                if (valid)
                {
                    log($"Signature verified: {details}");
                    return staged;
                }
                File.Delete(staged);
                reason = details;
            }
            problem = reason;
        }
        catch (Exception ex)
        {
            problem = ex.Message;
        }

        log($"Refusing self-update, package signature required: {problem}");
        DiscardRejected(flagFile, metadata.LocalFile);
        return null;
    }

    private static string? PrepareInstaller(SelfUpdateMetadata metadata, Action<string> log) =>
        PrepareInstaller(SelfUpdateFlagFile, metadata, PkgSignatureSettings.Load(), SelfUpdateStagingDir,
            dir => ManagedInstallsSecurity.IsAdminOnly(dir, out var reason) ? null : reason, log);

    /// <summary>
    /// Schedules a self-update to be performed on next service restart
    /// </summary>
    public static bool ScheduleSelfUpdate(string itemName, string version, string installerType, string localFile)
    {
        try
        {
            var flagData = $"""
                # Cimian Self-Update Scheduled
                Item: {itemName}
                Version: {version}
                InstallerType: {installerType}
                LocalFile: {localFile}
                ScheduledAt: {DateTime.Now:O}
                """;

            File.WriteAllText(SelfUpdateFlagFile, flagData);
            
            ConsoleLogger.Success("Self-update scheduled successfully. Cimian will update on next service restart.");
            return true;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Failed to create self-update flag file: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Clears the self-update flag file
    /// </summary>
    public static bool ClearSelfUpdateFlag()
    {
        try
        {
            if (File.Exists(SelfUpdateFlagFile))
            {
                File.Delete(SelfUpdateFlagFile);
            }
            return true;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Failed to clear self-update flag: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Launches the installer as a fully detached process so CimianWatcher can exit
    /// cleanly before the installer replaces its binary.  The caller should call
    /// Environment.Exit(0) immediately after this returns true.
    ///
    /// Flow: backup → clear flag → spawn detached installer → return true → caller exits.
    /// Windows SCM restarts CimianWatcher after the installer completes.
    /// </summary>
    public static bool LaunchDetachedSelfUpdate(Action<string> log)
    {
        if (!IsSelfUpdatePending())
        {
            log("No self-update pending. Nothing to do.");
            return false;
        }

        var (pending, metadata, error) = GetSelfUpdateStatus();
        if (error != null || metadata == null)
        {
            log($"Failed to read self-update metadata: {error}");
            return false;
        }

        log($"Launching detached self-update: {metadata.Item} v{metadata.Version}");

        if (!File.Exists(metadata.LocalFile))
        {
            log($"Installer file not found: {metadata.LocalFile}");
            ClearSelfUpdateFlag();
            return false;
        }

        if (!IsTrustedRequest(SelfUpdateFlagFile, metadata.LocalFile, out var untrusted))
        {
            log($"Refusing self-update: {untrusted}");
            ClearSelfUpdateFlag();
            return false;
        }

        var installerFile = PrepareInstaller(metadata, log);
        if (installerFile == null)
        {
            return false;
        }

        if (!CreateBackup())
        {
            log("Failed to create backup before self-update");
            return false;
        }

        // Clear the flag BEFORE launching the installer to prevent an infinite loop.
        ClearSelfUpdateFlag();
        log("Cleared self-update flag (pre-install)");

        if (DetachedCommand(metadata.InstallerType, installerFile, log) is not var (fileName, arguments))
        {
            return false;
        }

        try
        {
            // UseShellExecute=true creates a fully detached process — it survives the parent exit.
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };

            process.Start();
            log($"Detached installer process started (PID {process.Id}). CimianWatcher will now exit.");
            return true;
        }
        catch (Exception ex)
        {
            log($"Failed to launch detached installer: {ex.Message}");
            // Re-schedule so we retry on next SCM restart.
            ScheduleSelfUpdate(metadata.Item, metadata.Version, metadata.InstallerType, metadata.LocalFile);
            return false;
        }
    }

    /// <summary>
    /// The installer command for a detached self-update, or null when there is none. It takes
    /// only the prepared path, so the file that runs is the one that was checked.
    /// </summary>
    internal static (string FileName, string Arguments)? DetachedCommand(
        string installerType,
        string installerFile,
        Action<string> log,
        string sbinInstaller = @"C:\Program Files\sbin\installer.exe")
    {
        switch (installerType.ToLowerInvariant())
        {
            case "msi":
            {
                var logFile = Path.Combine(
                    CimianPaths.SelfUpdateLogsDir,
                    $"selfupdate-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
                return ("msiexec.exe", BuildMsiArguments(installerFile, logFile, log));
            }
            case "pkg":
            case "nupkg":
                if (!File.Exists(sbinInstaller))
                {
                    log($"sbin-installer not found at: {sbinInstaller}");
                    return null;
                }
                return (sbinInstaller, $"--pkg \"{installerFile}\" --target / --verbose");
            default:
                log($"Unsupported installer type for self-update: {installerType}");
                return null;
        }
    }

    /// <summary>
    /// Performs the actual self-update (called during service restart)
    /// </summary>
    public static bool PerformSelfUpdate()
    {
        if (!IsSelfUpdatePending())
        {
            ConsoleLogger.Info("No self-update pending. Nothing to do.");
            return true;
        }

        var (pending, metadata, error) = GetSelfUpdateStatus();
        if (error != null || metadata == null)
        {
            ConsoleLogger.Error($"Failed to read self-update metadata: {error}");
            return false;
        }

        ConsoleLogger.Info($"Performing scheduled Cimian self-update: {metadata.Item} v{metadata.Version}");

        // Verify the installer file exists
        if (!File.Exists(metadata.LocalFile))
        {
            ConsoleLogger.Error($"Installer file not found: {metadata.LocalFile}");
            ClearSelfUpdateFlag();
            return false;
        }

        if (!IsTrustedRequest(SelfUpdateFlagFile, metadata.LocalFile, out var untrusted))
        {
            ConsoleLogger.Error($"Refusing self-update: {untrusted}");
            ClearSelfUpdateFlag();
            return false;
        }

        var installerFile = PrepareInstaller(metadata, ConsoleLogger.Info);
        if (installerFile == null)
        {
            return false;
        }

        // Create backup of current installation
        if (!CreateBackup())
        {
            ConsoleLogger.Error("Failed to create backup before self-update");
            return false;
        }

        // Clear the flag file BEFORE running the installer.
        // The MSI's custom action will taskkill cimiwatcher.exe during install,
        // so we must clear the flag now to prevent an infinite self-update loop
        // on service restart.
        ClearSelfUpdateFlag();
        ConsoleLogger.Info("Cleared self-update flag (pre-install)");

        // Execute the update based on installer type
        bool success = metadata.InstallerType.ToLowerInvariant() switch
        {
            "msi" => PerformMsiUpdate(installerFile, metadata.Item),
            "pkg" => PerformPkgUpdate(installerFile, metadata.Item),
            "nupkg" => PerformNupkgUpdate(installerFile, metadata.Item),
            _ => HandleUnsupportedInstaller(metadata.InstallerType)
        };

        if (success)
        {
            CleanupAfterSuccess();
            ConsoleLogger.Success("Cimian self-update completed successfully");
        }
        else
        {
            ConsoleLogger.Warn("Self-update failed, attempting rollback...");
            if (PerformRollback())
            {
                ConsoleLogger.Info("Rollback completed successfully");
            }
            else
            {
                ConsoleLogger.Error("Rollback failed!");
            }
            // Re-schedule the self-update for retry on next service restart
            ScheduleSelfUpdate(metadata.Item, metadata.Version,
                metadata.InstallerType, metadata.LocalFile);
        }

        return success;
    }

    private static SelfUpdateMetadata ParseMetadata(string flagData)
    {
        var metadata = new SelfUpdateMetadata();
        var lines = flagData.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith('#'))
                continue;

            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
                continue;

            var key = line[..colonIndex].Trim();
            var value = line[(colonIndex + 1)..].Trim();

            switch (key)
            {
                case "Item": metadata.Item = value; break;
                case "Version": metadata.Version = value; break;
                case "InstallerType": metadata.InstallerType = value; break;
                case "LocalFile": metadata.LocalFile = value; break;
                case "ScheduledAt": metadata.ScheduledAt = value; break;
            }
        }

        return metadata;
    }

    private static bool CreateBackup()
    {
        try
        {
            ConsoleLogger.Info("Creating backup of current Cimian installation...");

            // Remove any existing backup
            if (Directory.Exists(SelfUpdateBackupDir))
            {
                Directory.Delete(SelfUpdateBackupDir, recursive: true);
            }

            // Create backup directory
            Directory.CreateDirectory(SelfUpdateBackupDir);

            // Copy all files from install dir to backup
            if (Directory.Exists(CimianInstallDir))
            {
                foreach (var file in Directory.GetFiles(CimianInstallDir))
                {
                    var destFile = Path.Combine(SelfUpdateBackupDir, Path.GetFileName(file));
                    File.Copy(file, destFile, overwrite: true);
                }
                ConsoleLogger.Info($"Backup created at {SelfUpdateBackupDir}");
            }

            return true;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Failed to create backup: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// REINSTALL=ALL is only valid for a product that is already installed. Every
    /// CimianTools build carries a fresh ProductCode, so on an upgrade Windows
    /// Installer saw REINSTALL on an unknown product, ran a "maintenance" pass that
    /// skipped RemoveExistingProducts, logged "Installation completed successfully"
    /// and changed nothing - hosts that only had this path stayed on their old
    /// build for weeks. Ask the MSI for its ProductCode and pass the repair
    /// properties only when that exact product is present.
    /// </summary>
    internal static string BuildMsiArguments(string msiPath, string logFile, Action<string> log)
    {
        var baseArgs = $"/i \"{msiPath}\" /quiet /norestart /l*v \"{logFile}\"";
        var productCode = TryReadProductCode(msiPath);
        if (productCode == null)
        {
            log("Could not read ProductCode from MSI; running a plain install");
            return baseArgs;
        }

        var state = MsiQueryProductStateW(productCode);
        if (state == INSTALLSTATE_DEFAULT)
        {
            log($"ProductCode {productCode} is already installed; running a repair (REINSTALL=ALL)");
            return baseArgs + " REINSTALLMODE=vamus REINSTALL=ALL";
        }

        log($"ProductCode {productCode} not installed (state {state}); running a plain install so the major upgrade removes the previous build");
        return baseArgs;
    }

    private const int INSTALLSTATE_DEFAULT = 5;
    private const uint MSIOPENPACKAGEFLAGS_IGNOREMACHINESTATE = 1;
    private const uint INSTALLUILEVEL_NONE = 2;

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductStateW(string productCode);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenPackageExW(string packagePath, uint options, out IntPtr product);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductPropertyW(IntPtr product, string property, StringBuilder value, ref uint length);

    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(IntPtr handle);

    [DllImport("msi.dll")]
    private static extern uint MsiSetInternalUI(uint uiLevel, IntPtr window);

    private static string? TryReadProductCode(string msiPath)
    {
        var handle = IntPtr.Zero;
        try
        {
            MsiSetInternalUI(INSTALLUILEVEL_NONE, IntPtr.Zero);
            if (MsiOpenPackageExW(msiPath, MSIOPENPACKAGEFLAGS_IGNOREMACHINESTATE, out handle) != 0 || handle == IntPtr.Zero)
            {
                return null;
            }

            var buffer = new StringBuilder(64);
            var length = (uint)buffer.Capacity;
            if (MsiGetProductPropertyW(handle, "ProductCode", buffer, ref length) != 0)
            {
                return null;
            }

            var code = buffer.ToString().Trim();
            return code.Length > 0 ? code : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                MsiCloseHandle(handle);
            }
        }
    }

    private static bool PerformMsiUpdate(string msiPath, string itemName)
    {
        try
        {
            ConsoleLogger.Info($"Executing MSI update: {msiPath}");

            var logFile = Path.Combine(
                CimianPaths.SelfUpdateLogsDir,
                $"selfupdate-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            // Ensure log directory exists
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "msiexec.exe",
                    Arguments = BuildMsiArguments(msiPath, logFile, ConsoleLogger.Info),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            process.Start();
            process.WaitForExit(TimeSpan.FromMinutes(10));

            if (process.ExitCode == 0)
            {
                ConsoleLogger.Success($"MSI update completed successfully (exit code: {process.ExitCode})");
                return true;
            }
            else
            {
                ConsoleLogger.Error($"MSI update failed with exit code: {process.ExitCode}");
                ConsoleLogger.Info($"See log file: {logFile}");
                return false;
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"MSI update failed: {ex.Message}");
            return false;
        }
    }

    // TODO(pkg-sunset): Remove PerformPkgUpdate method
    private static bool PerformPkgUpdate(string pkgPath, string itemName)
    {
        // .pkg files are installed using sbin-installer (C:\Program Files\sbin\installer.exe)
        // This is the primary installation method for Cimian packages
        return PerformSbinInstallerUpdate(pkgPath, itemName);
    }

    private static bool PerformNupkgUpdate(string nupkgPath, string itemName)
    {
        // .nupkg files are also installed using sbin-installer
        // sbin-installer handles both .pkg and .nupkg formats
        return PerformSbinInstallerUpdate(nupkgPath, itemName);
    }

    /// <summary>
    /// Performs installation using sbin-installer (C:\Program Files\sbin\installer.exe)
    /// This is the primary package installer for Cimian, supporting .pkg and .nupkg formats.
    /// Command: installer.exe --pkg &lt;path&gt; --target / --verbose
    /// </summary>
    private static bool PerformSbinInstallerUpdate(string packagePath, string itemName)
    {
        const string SbinInstallerPath = @"C:\Program Files\sbin\installer.exe";

        try
        {
            // Verify sbin-installer exists
            if (!File.Exists(SbinInstallerPath))
            {
                ConsoleLogger.Error($"sbin-installer not found at: {SbinInstallerPath}");
                ConsoleLogger.Info("sbin-installer is required for .pkg/.nupkg installation.");
                ConsoleLogger.Info("Install the SbinInstaller package first.");
                return false;
            }

            ConsoleLogger.Info($"Installing package with sbin-installer: {packagePath}");

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = SbinInstallerPath,
                    Arguments = $"--pkg \"{packagePath}\" --target / --verbose",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            process.Start();
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromMinutes(15));

            if (process.ExitCode == 0)
            {
                ConsoleLogger.Success($"sbin-installer completed successfully for {itemName}");
                if (!string.IsNullOrEmpty(output))
                {
                    // Log first 500 chars of output for context
                    var truncatedOutput = output.Length > 500 ? output[..500] + "..." : output;
                    ConsoleLogger.Detail($"Installer output: {truncatedOutput}");
                }
                return true;
            }
            else
            {
                ConsoleLogger.Error($"sbin-installer failed with exit code: {process.ExitCode}");
                if (!string.IsNullOrEmpty(error))
                    ConsoleLogger.Error($"Error output: {error}");
                if (!string.IsNullOrEmpty(output))
                    ConsoleLogger.Error($"Standard output: {output}");
                return false;
            }
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"sbin-installer execution failed: {ex.Message}");
            return false;
        }
    }

    private static bool HandleUnsupportedInstaller(string installerType)
    {
        ConsoleLogger.Error($"Unsupported installer type for self-update: {installerType}");
        return false;
    }

    private static bool PerformRollback() => PerformRollback(SelfUpdateBackupDir, CimianInstallDir);

    /// <summary>
    /// Copies the backup in <paramref name="backupDir"/> back over <paramref name="installDir"/>.
    /// Every file is checked before anything is copied: one that anybody but SYSTEM or
    /// Administrators could have changed refuses the whole rollback, since skipping it would
    /// leave a mix of the two versions and copying it would run a user's file as SYSTEM.
    /// </summary>
    internal static bool PerformRollback(string backupDir, string installDir)
    {
        try
        {
            if (!Directory.Exists(backupDir))
            {
                ConsoleLogger.Warn("No backup directory found for rollback");
                return false;
            }

            // The backup is copied into Program Files and run as SYSTEM.
            if (!ManagedInstallsSecurity.IsAdminOnly(backupDir, out var untrusted))
            {
                ConsoleLogger.Error($"Refusing rollback: {untrusted}");
                return false;
            }

            var files = Directory.GetFiles(backupDir);
            foreach (var file in files)
            {
                if (!ManagedInstallsSecurity.IsSafeToExecute(file, out var fileReason))
                {
                    ConsoleLogger.Error($"Refusing rollback: {fileReason}. Nothing was copied.");
                    return false;
                }
            }

            ConsoleLogger.Info("Rolling back to previous version...");
            foreach (var file in files)
            {
                File.Copy(file, Path.Combine(installDir, Path.GetFileName(file)), overwrite: true);
            }

            ConsoleLogger.Info("Rollback completed");
            return true;
        }
        catch (Exception ex)
        {
            ConsoleLogger.Error($"Rollback failed: {ex.Message}");
            return false;
        }
    }

    private static void CleanupAfterSuccess()
    {
        try
        {
            // Remove the self-update flag file
            ClearSelfUpdateFlag();

            // Remove the backup directory
            if (Directory.Exists(SelfUpdateBackupDir))
            {
                Directory.Delete(SelfUpdateBackupDir, recursive: true);
            }

            ConsoleLogger.Info("Self-update cleanup completed");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Cleanup after self-update had issues: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes a stale SelfUpdateBackup directory left behind after a successful
    /// detached self-update.  In the detached path the installer runs after
    /// CimianWatcher exits, so CleanupAfterSuccess never executes.  Call this on
    /// service startup when no self-update is pending — its presence means the
    /// new version is running and the backup is no longer needed.
    /// </summary>
    public static void CleanupStaleBackup()
    {
        if (IsSelfUpdatePending())
            return;

        if (!Directory.Exists(SelfUpdateBackupDir))
            return;

        try
        {
            Directory.Delete(SelfUpdateBackupDir, recursive: true);
            ConsoleLogger.Info($"Removed stale self-update backup: {SelfUpdateBackupDir}");
        }
        catch (Exception ex)
        {
            ConsoleLogger.Warn($"Failed to remove stale self-update backup: {ex.Message}");
        }
    }
}
