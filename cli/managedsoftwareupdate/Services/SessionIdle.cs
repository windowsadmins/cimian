using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// How long a session has gone without keyboard or mouse input. Only a process inside the
/// session can say: GetLastInputInfo answers for the caller's own session, and the session
/// service leaves the last input time of a console session empty. A run in another session
/// therefore starts this program there, as that user, and reads its exit code.
/// </summary>
internal static class SessionIdle
{
    public const string Argument = "--report-session-idle";

    // Exit codes carry the seconds above this base, so that a failed start, a crash or an
    // older build cannot be mistaken for an answer.
    private const int Base = 0x43000000;
    private const int Longest = 7 * 24 * 60 * 60;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static int Encode(TimeSpan idle) => Base + (int)Math.Clamp(idle.TotalSeconds, 0, Longest);

    public static TimeSpan? Decode(int exitCode) =>
        exitCode is >= Base and <= Base + Longest ? TimeSpan.FromSeconds(exitCode - Base) : null;

    /// <summary>The answer for the caller's own session, as an exit code; 1 when unknown.</summary>
    public static int ReportOwn() => Own() is { } idle ? Encode(idle) : 1;

    /// <summary>The idle time of a session, or null when it cannot be determined.</summary>
    public static TimeSpan? Read(int sessionId)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.SessionId == sessionId ? Own() : Ask(sessionId);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static TimeSpan? Own()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return null;

        // Both are 32-bit tick counts, so the difference survives the wrap at 49 days.
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    private static TimeSpan? Ask(int sessionId)
    {
        var program = Environment.ProcessPath;
        // Only SYSTEM may take another session's token.
        if (program is null || !WTSQueryUserToken(sessionId, out var token))
            return null;

        var environment = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out environment, token, false))
                return null;

            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
            var commandLine = $"\"{program}\" {Argument}".ToCharArray().Append('\0').ToArray();
            if (!CreateProcessAsUser(token, program, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    CreateNoWindow | CreateUnicodeEnvironment, environment, null, ref startup, out var started))
                return null;

            try
            {
                if (WaitForSingleObject(started.Process, (uint)Timeout.TotalMilliseconds) != 0)
                {
                    TerminateProcess(started.Process, 1);
                    return null;
                }
                return GetExitCodeProcess(started.Process, out var exitCode) ? Decode(exitCode) : null;
            }
            finally
            {
                CloseHandle(started.Thread);
                CloseHandle(started.Process);
            }
        }
        finally
        {
            if (environment != IntPtr.Zero)
                DestroyEnvironmentBlock(environment);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll")]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(
        IntPtr token, string application, char[] commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
