using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>Whether somebody is at a session.</summary>
internal enum SessionActivity { Active, Idle, Locked, Disconnected, Unknown }

/// <summary>Whether a screen, local or remote desktop, is attached to a session.</summary>
internal enum SessionConnection { Connected, Disconnected, Unknown }

/// <summary>
/// A Windows session somebody is signed in to. <paramref name="Locked"/> and
/// <paramref name="Idle"/> are null when Windows would not say.
/// </summary>
internal sealed record UserSession(int Id, string User, SessionConnection Connection, bool? Locked, TimeSpan? Idle)
{
    /// <summary>Input more recent than this means somebody is working.</summary>
    public static readonly TimeSpan ActiveWithin = TimeSpan.FromMinutes(5);

    public SessionActivity Activity => this switch
    {
        { Connection: SessionConnection.Disconnected } => SessionActivity.Disconnected,
        { Connection: SessionConnection.Unknown } => SessionActivity.Unknown,
        { Locked: true } => SessionActivity.Locked,
        { Idle: null } => SessionActivity.Unknown,
        _ => Idle < ActiveWithin ? SessionActivity.Active : SessionActivity.Idle,
    };

    /// <summary>Somebody is working here, or might be.</summary>
    public bool MayBeInUse => Activity is SessionActivity.Active or SessionActivity.Unknown;

    /// <summary>Somebody is signed in and connected, and is known not to be working.</summary>
    public bool CanSignOut => Activity is SessionActivity.Idle or SessionActivity.Locked;
}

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
        "Software updates need you to sign out. Save your work and sign out. " +
        "If this computer stays unused, you will be signed out in 5 minutes.";

    /// <summary>
    /// Why an unattended run must not disrupt the signed-in users, or null when none of them
    /// is working. Not being able to tell counts as working.
    /// </summary>
    public static string? WhyInUse(IUserSessions sessions)
    {
        try
        {
            var busy = sessions.List().Where(s => s.MayBeInUse).Select(Describe).ToList();
            return busy.Count == 0 ? null : string.Join("; ", busy);
        }
        catch (Exception ex)
        {
            return $"could not list user sessions: {ex.Message}";
        }
    }

    public static string Describe(UserSession session) => session.Activity switch
    {
        SessionActivity.Active => $"{session.User} is working (session {session.Id})",
        SessionActivity.Unknown => $"cannot tell whether {session.User} is working (session {session.Id})",
        SessionActivity.Disconnected => $"{session.User} has a disconnected session (session {session.Id})",
        SessionActivity.Locked => $"{session.User} has a locked session (session {session.Id})",
        _ => $"{session.User} is away (session {session.Id})",
    };

    /// <summary>
    /// Warns every user whose session is locked or unused, waits, then signs out those still
    /// not working. A session in use, or one that cannot be judged, is never signed out, and
    /// disconnected sessions are left alone because nobody is there to save the work in them.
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

        var targets = found.Where(s => s.CanSignOut).ToList();
        var left = found.Where(s => !s.CanSignOut).ToList();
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
            // Someone may have signed out, or in, or come back while we waited.
            var now = sessions.List()
                .Where(s => targets.Any(t => t.Id == s.Id && t.User == s.User))
                .ToList();
            targets = now.Where(s => s.CanSignOut).ToList();
            left.AddRange(now.Where(s => !s.CanSignOut));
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
    private const int StateShadow = 3;
    private const int StateDisconnected = 4;
    private const int InfoUserName = 5;
    private const int InfoSessionEx = 25;
    private const int SessionLocked = 0;
    private const int SessionUnlocked = 1;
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
                // The services session and the sign-in screen have no user. A live session
                // whose user cannot be read is kept, as one nothing is known about.
                if (user is null && info.State == StateActive)
                    sessions.Add(new UserSession(info.SessionId, "an unknown user", SessionConnection.Unknown, null, null));
                else if (!string.IsNullOrEmpty(user))
                    sessions.Add(Read(info.SessionId, user, info.State));
            }
            return sessions;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static UserSession Read(int sessionId, string user, int state)
    {
        var connection = state switch
        {
            StateActive or StateShadow => SessionConnection.Connected,
            StateDisconnected => SessionConnection.Disconnected,
            _ => SessionConnection.Unknown,
        };
        if (connection != SessionConnection.Connected)
            return new UserSession(sessionId, user, connection, null, null);

        var locked = IsLocked(sessionId);
        var idle = locked == true ? null : SessionIdle.Read(sessionId);
        return new UserSession(sessionId, user, connection, locked, idle);
    }

    internal static bool? IsLocked(int sessionId)
    {
        if (!WTSQuerySessionInformation(CurrentServer, sessionId, InfoSessionEx, out var buffer, out var bytes))
            return null;

        try
        {
            // WTSINFOEX: Level, then SessionId, SessionState and SessionFlags from offset 8.
            if (bytes < 20 || Marshal.ReadInt32(buffer) != 1)
                return null;
            return Marshal.ReadInt32(buffer, 16) switch
            {
                SessionLocked => true,
                SessionUnlocked => false,
                _ => null,
            };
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

    private static string? UserName(int sessionId)
    {
        if (!WTSQuerySessionInformation(CurrentServer, sessionId, InfoUserName, out var buffer, out _))
            return null;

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
