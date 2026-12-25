using System;
using System.Collections.Generic;
using System.Globalization;

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>What a notification button asks Windows to do.</summary>
public enum PowerActionKind
{
    Restart,
    LogOut,
}

/// <summary>
/// The Restart Now and Log Out Now notification buttons.
/// </summary>
/// <remarks>
/// Only a notification button reaches this; a cimian:// link cannot express it. The command
/// runs as the signed-in user and never forces: a program with unsaved work holds up the
/// restart or sign-out, and Windows asks the user about it.
/// </remarks>
public static class PowerAction
{
    public const string RestartNowAction = "restartNow";
    public const string LogOutNowAction = "logoutNow";
    public const string StampArgument = "session";

    // The boot time is worked out from the uptime, so it moves when the clock is corrected.
    private const long BootTimeToleranceSeconds = 120;

    /// <summary>The action a clicked button asks for; null for any other click.</summary>
    public static PowerActionKind? For(IDictionary<string, string> arguments)
    {
        if (!arguments.TryGetValue("action", out var action))
            return null;

        return action switch
        {
            RestartNowAction => PowerActionKind.Restart,
            LogOutNowAction => PowerActionKind.LogOut,
            _ => null,
        };
    }

    /// <summary>
    /// Arguments for shutdown.exe. There is no <c>/f</c>, and the delay stays at zero because
    /// any longer delay implies it.
    /// </summary>
    public static string ShutdownArguments(PowerActionKind action) =>
        action == PowerActionKind.Restart ? "/r /t 0" : "/l";

    /// <summary>Identifies the boot and sign-in a notification was shown in.</summary>
    public static string Stamp(long bootUnixSeconds, int sessionId) =>
        string.Create(CultureInfo.InvariantCulture, $"{bootUnixSeconds}-{sessionId}");

    /// <summary>
    /// False for a button clicked after the machine has restarted or the user has signed in
    /// again: the notification stays in the notification centre, and acting on it then would
    /// restart for no reason.
    /// </summary>
    public static bool IsCurrent(IDictionary<string, string> arguments, long bootUnixSeconds, int sessionId)
    {
        if (!arguments.TryGetValue(StampArgument, out var stamp))
            return false;

        var parts = stamp.Split('-');
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var boot)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var session)
            && session == sessionId
            && Math.Abs(boot - bootUnixSeconds) <= BootTimeToleranceSeconds;
    }
}
