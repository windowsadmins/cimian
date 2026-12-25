using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>A Windows session somebody is signed in to.</summary>
internal sealed record UserSession(int Id, string User, bool Active);

/// <summary>The session calls a sign-out needs; replaced in tests.</summary>
internal interface IUserSessions
{
    IReadOnlyList<UserSession> List();
    void Warn(int sessionId, string title, string message, int seconds);
    void SignOut(int sessionId);
}

/// <summary>What a sign-out did, so the run can say so.</summary>
internal sealed record SignOutResult(
    IReadOnlyList<UserSession> SignedOut,
    IReadOnlyList<UserSession> LeftSignedIn,
    IReadOnlyList<string> Errors);

/// <summary>
/// Signs users out from the service account. <c>shutdown /l</c> only ends the caller's own
/// session, and a scheduled run has no user in its session.
/// </summary>
internal static class SessionSignOut
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    private const string Title = "Managed Software Center";
    private const string Message =
        "Software updates need you to sign out. Save your work now: you will be signed out in 5 minutes.";

    /// <summary>
    /// Warns every active user, waits, then signs them out. Disconnected sessions are left
    /// alone, because nobody is there to save the work in them.
    /// </summary>
    public static SignOutResult Run(IUserSessions sessions, Action<TimeSpan> wait)
    {
        var errors = new List<string>();
        var signedOut = new List<UserSession>();
        IReadOnlyList<UserSession> found;
        try
        {
            found = sessions.List();
        }
        catch (Exception ex)
        {
            errors.Add($"Could not list user sessions: {ex.Message}");
            return new SignOutResult(signedOut, [], errors);
        }

        var targets = found.Where(s => s.Active).ToList();
        var left = found.Where(s => !s.Active).ToList();
        if (targets.Count == 0)
            return new SignOutResult(signedOut, left, errors);

        foreach (var session in targets)
        {
            try
            {
                sessions.Warn(session.Id, Title, Message, (int)Grace.TotalSeconds);
            }
            catch (Exception ex)
            {
                errors.Add($"Could not warn {session.User}: {ex.Message}");
            }
        }

        wait(Grace);

        try
        {
            // Someone may have signed out, or in, while we waited.
            var now = sessions.List();
            targets = targets.Where(t => now.Any(s => s.Id == t.Id && s.User == t.User)).ToList();
        }
        catch (Exception ex)
        {
            errors.Add($"Could not list user sessions: {ex.Message}");
            return new SignOutResult(signedOut, left, errors);
        }

        foreach (var session in targets)
        {
            try
            {
                sessions.SignOut(session.Id);
                signedOut.Add(session);
            }
            catch (Exception ex)
            {
                errors.Add($"Could not sign out {session.User}: {ex.Message}");
            }
        }

        return new SignOutResult(signedOut, left, errors);
    }
}

/// <summary>The Windows Terminal Services calls behind <see cref="IUserSessions"/>.</summary>
internal sealed class WtsUserSessions : IUserSessions
{
    private static readonly IntPtr CurrentServer = IntPtr.Zero;
    private const int StateActive = 0;
    private const int InfoUserName = 5;
    private const int IconWarning = 0x30;

    public IReadOnlyList<UserSession> List()
    {
        if (!WTSEnumerateSessions(CurrentServer, 0, 1, out var buffer, out var count))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var sessions = new List<UserSession>();
            var size = Marshal.SizeOf<SessionInfo>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<SessionInfo>(buffer + i * size);
                var user = UserName(info.SessionId);
                // The services session and the sign-in screen have no user.
                if (user.Length > 0)
                    sessions.Add(new UserSession(info.SessionId, user, info.State == StateActive));
            }
            return sessions;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    public void Warn(int sessionId, string title, string message, int seconds)
    {
        if (!WTSSendMessage(CurrentServer, sessionId, title, title.Length * 2, message, message.Length * 2,
                IconWarning, seconds, out _, false))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void SignOut(int sessionId)
    {
        if (!WTSLogoffSession(CurrentServer, sessionId, false))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static string UserName(int sessionId)
    {
        if (!WTSQuerySessionInformation(CurrentServer, sessionId, InfoUserName, out var buffer, out _))
            return string.Empty;

        try
        {
            return Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public int SessionId;
        public IntPtr StationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSSendMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSSendMessage(
        IntPtr server, int sessionId, string title, int titleBytes, string message, int messageBytes,
        int style, int timeoutSeconds, out int response, bool wait);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(IntPtr server, int sessionId, bool wait);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
