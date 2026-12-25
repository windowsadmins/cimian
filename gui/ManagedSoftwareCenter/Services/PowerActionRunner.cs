using System.Diagnostics;

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// Carries out a clicked Restart Now or Log Out Now button.
/// </summary>
internal static class PowerActionRunner
{
    // shutdown.exe: a restart or shutdown has already been scheduled.
    private const int AlreadyScheduled = 1190;

    public static long BootUnixSeconds =>
        DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Environment.TickCount64 / 1000;

    public static int SessionId => Process.GetCurrentProcess().SessionId;

    public static string CurrentStamp => PowerAction.Stamp(BootUnixSeconds, SessionId);

    /// <summary>Null when Windows accepted the request, otherwise what to tell the user.</summary>
    public static string? Run(PowerActionKind action)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                // Full path, so nothing named shutdown.exe elsewhere can be picked up.
                FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                Arguments = PowerAction.ShutdownArguments(action),
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            if (process is null || !process.WaitForExit(10_000) || process.ExitCode == 0)
                return null;

            if (process.ExitCode == AlreadyScheduled)
                return "A restart is already scheduled.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"shutdown.exe failed: {ex.Message}");
        }

        return action == PowerActionKind.Restart
            ? "Windows did not allow the restart. Save your work, then restart from the Start menu."
            : "Windows did not allow the sign-out. Save your work, then sign out from the Start menu.";
    }
}
