// ProvisioningMode.cs - The flag that lifts install_window while a device is provisioned.

namespace Cimian.Core.Services;

/// <summary>
/// install_window keeps large installs and updates to the hours a machine is idle. On a
/// device that is being provisioned that is the wrong trade: nobody is using it yet, and
/// a two-hour nightly window can stretch a fresh build across several days. While the
/// provisioning flag is present, managedsoftwareupdate does not enforce install_window.
/// </summary>
/// <remarks>
/// The provisioning workflow writes the flag (<c>managedsoftwareupdate --set-provisioning-mode</c>
/// or any SYSTEM script). managedsoftwareupdate removes it itself once a run finishes with
/// nothing deferred and nothing failed under the same ClientIdentifier it started with,
/// so a manifest switch mid-run (provisioning manifest to production manifest) keeps it
/// for the next run. A flag older than <see cref="MaxAge"/> is ignored and removed, so a
/// device stuck on a failing item cannot run outside its windows indefinitely.
/// </remarks>
public static class ProvisioningMode
{
    /// <summary>How long a flag is honoured after it was written.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>Whether the flag at <paramref name="path"/> is present and not expired.</summary>
    public static bool IsActive(string path, DateTime utcNow, out DateTime? setAtUtc)
    {
        setAtUtc = null;
        if (!File.Exists(path)) return false;

        try
        {
            setAtUtc = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return false;
        }

        var age = utcNow - setAtUtc.Value;
        // A timestamp in the future (clock change, copied file) counts as just written.
        return age < MaxAge;
    }

    /// <summary>Writes the flag, restarting its age.</summary>
    public static void Enable(string path, DateTime utcNow)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, $"Provisioning mode enabled at: {utcNow:O}\n");
        File.SetLastWriteTimeUtc(path, utcNow);
    }

    /// <summary>Removes the flag. Returns true when one was there.</summary>
    public static bool Clear(string path)
    {
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <summary>
    /// Whether a finished run has converged, so the flag can go: nothing was deferred,
    /// nothing failed, and the ClientIdentifier did not change while the run was going.
    /// </summary>
    public static bool HasConverged(
        string? clientIdentifierAtStart,
        string? clientIdentifierNow,
        int deferredCount,
        bool allSucceeded) =>
        allSucceeded
        && deferredCount == 0
        && string.Equals(clientIdentifierAtStart ?? "", clientIdentifierNow ?? "", StringComparison.OrdinalIgnoreCase);
}
