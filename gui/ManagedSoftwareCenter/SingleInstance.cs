using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using Cimian.Core.Services;

namespace Cimian.GUI.ManagedSoftwareCenter;

/// <summary>
/// Keeps Managed Software Center to one window per user.
/// </summary>
internal static class SingleInstance
{
    private const string Key = "ManagedSoftwareCenter";

    private static readonly object Gate = new();
    private static DispatcherQueue? s_queue;
    private static Action<AppLink?>? s_show;
    private static bool s_waiting;
    private static AppLink? s_waitingLink;

    /// <summary>
    /// True when another instance is running and has taken this start over, so this
    /// process should end. A failure to reach it lets this one carry on.
    /// </summary>
    public static bool RedirectToRunningApp(Action<string> log)
    {
        try
        {
            var owner = AppInstance.FindOrRegisterForKey(Key);
            if (owner.IsCurrent)
            {
                owner.Activated += OnActivated;
                return false;
            }

            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Redirecting also hands over the right to take the foreground.
            // Off the STA thread, which has to stay free while the other side answers.
            var redirect = Task.Run(() => owner.RedirectActivationToAsync(activation).AsTask());
            if (redirect.Wait(TimeSpan.FromSeconds(10)))
                return true;

            log("The running instance did not answer; starting a new one.");
        }
        catch (Exception ex)
        {
            log($"Could not hand over to the running instance: {ex.GetType().Name}: {ex.Message}");
        }

        return false;
    }

    /// <summary>Called once the window exists; delivers anything that arrived before it.</summary>
    public static void Attach(DispatcherQueue queue, Action<AppLink?> show)
    {
        lock (Gate)
        {
            s_queue = queue;
            s_show = show;
            if (s_waiting)
            {
                var link = s_waitingLink;
                s_waiting = false;
                queue.TryEnqueue(() => show(link));
            }
        }
    }

    public static void BringToFront(nint window) => SetForegroundWindow(window);

    // Raised on a background thread.
    private static void OnActivated(object? sender, AppActivationArguments activation)
    {
        AppLink? link = null;
        if (activation.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch)
            link = AppLink.FromArguments(AppLink.ArgumentsOf(launch.Arguments));

        lock (Gate)
        {
            if (s_queue is { } queue && s_show is { } show)
            {
                queue.TryEnqueue(() => show(link));
            }
            else
            {
                s_waiting = true;
                s_waitingLink = link ?? s_waitingLink;
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
}
