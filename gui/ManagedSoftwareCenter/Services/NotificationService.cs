// NotificationService.cs - Windows toast notifications for Software Center (WinUI 3)
// Uses Microsoft.Windows.AppNotifications from WindowsAppSDK

using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// Service for Windows toast notifications
/// Mirrors Munki MSC notification patterns
/// </summary>
public class NotificationService : INotificationService
{
    private readonly ILogger<NotificationService>? _logger;
    private bool _initialized;

    public NotificationService(ILogger<NotificationService>? logger = null)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public void Initialize()
    {
        if (_initialized) return;

        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnNotificationInvoked;
            manager.Register();
            _initialized = true;
            _logger?.LogInformation("Notification service initialized");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to initialize notification service");
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs e)
    {
        // This runs on a background thread; App moves to the window's thread.
        if (PowerAction.For(e.Arguments) is { } action)
            PerformPowerAction(action, e.Arguments);
        else if (NotificationRoute.For(e.Arguments) is { } page)
            App.OpenFromNotification(page);
    }

    /// <inheritdoc />
    public bool PerformPowerAction(PowerActionKind action, IDictionary<string, string> arguments)
    {
        if (!PowerAction.IsCurrent(arguments, PowerActionRunner.BootUnixSeconds, PowerActionRunner.SessionId))
        {
            _logger?.LogInformation("Ignored {Action} from an earlier session", action);
            return false;
        }

        if (PowerActionRunner.Run(action) is { } problem)
        {
            try
            {
                AppNotificationManager.Default.Show(new AppNotificationBuilder()
                    .AddArgument("action", "viewUpdates")
                    .AddText(action == PowerActionKind.Restart ? "Restart not started" : "Sign-out not started")
                    .AddText(problem)
                    .BuildNotification());
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to show {Action} problem", action);
            }
        }

        return true;
    }

    /// <inheritdoc />
    public void ShowUpdatesAvailable(int updateCount)
    {
        try
        {
            if (updateCount == 0)
            {
                AppNotificationManager.Default.Show(new AppNotificationBuilder()
                    .AddArgument("action", "viewUpdates")
                    .AddText("Your software is up to date")
                    .BuildNotification());
                return;
            }

            var title = updateCount == 1 
                ? "1 update available" 
                : $"{updateCount} updates available";

            var builder = new AppNotificationBuilder()
                .AddArgument("action", "viewUpdates")
                .AddText(title)
                .AddText("Open Software Center to install updates.")
                .AddButton(new AppNotificationButton("View Updates")
                    .AddArgument("action", "viewUpdates"))
                .AddButton(new AppNotificationButton("Later")
                    .AddArgument("action", "dismiss"));

            AppNotificationManager.Default.Show(builder.BuildNotification());

            _logger?.LogDebug("Showed updates available notification: {Count}", updateCount);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show updates available notification");
        }
    }

    /// <inheritdoc />
    public void ShowInstallComplete(string itemName, string displayName)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "viewItem")
                .AddArgument("item", itemName)
                .AddText("Installation complete")
                .AddText($"{displayName} has been installed successfully.");

            AppNotificationManager.Default.Show(builder.BuildNotification());

            _logger?.LogDebug("Showed install complete notification: {Item}", itemName);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show install complete notification");
        }
    }

    /// <inheritdoc />
    public void ShowInstallFailed(string itemName, string displayName, string? errorMessage = null)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "viewItem")
                .AddArgument("item", itemName)
                .AddText("Installation failed")
                .AddText($"Failed to install {displayName}.");

            if (!string.IsNullOrEmpty(errorMessage))
            {
                builder.AddText(errorMessage);
            }

            AppNotificationManager.Default.Show(builder.BuildNotification());

            _logger?.LogDebug("Showed install failed notification: {Item}", itemName);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show install failed notification");
        }
    }

    /// <inheritdoc />
    public void ShowRemoveComplete(string displayName)
    {
        try
        {
            // Opens Updates, not the item: a removed item may no longer have a page.
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "viewUpdates")
                .AddText("Removal complete")
                .AddText($"{displayName} has been removed.");

            AppNotificationManager.Default.Show(builder.BuildNotification());

            _logger?.LogDebug("Showed removal complete notification: {Item}", displayName);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show removal complete notification");
        }
    }

    /// <inheritdoc />
    public void ShowRemoveFailed(string displayName, string? errorMessage = null)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "viewUpdates")
                .AddText("Removal failed")
                .AddText($"{displayName} could not be removed.");

            if (!string.IsNullOrEmpty(errorMessage))
            {
                builder.AddText(errorMessage);
            }

            AppNotificationManager.Default.Show(builder.BuildNotification());

            _logger?.LogDebug("Showed removal failed notification: {Item}", displayName);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show removal failed notification");
        }
    }

    /// <inheritdoc />
    public void ShowRestartRequired()
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "restart")
                .AddText("Restart required")
                .AddText("A restart is required to complete software updates.")
                .AddButton(new AppNotificationButton("Restart Now")
                    .AddArgument("action", PowerAction.RestartNowAction)
                    .AddArgument(PowerAction.StampArgument, PowerActionRunner.CurrentStamp))
                .AddButton(new AppNotificationButton("Later")
                    .AddArgument("action", "restartLater"));

            var notification = builder.BuildNotification();
            notification.ExpiresOnReboot = true;
            AppNotificationManager.Default.Show(notification);

            _logger?.LogDebug("Showed restart required notification");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show restart required notification");
        }
    }

    /// <inheritdoc />
    public void ShowLogoutRequired()
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "logout")
                .AddText("Logout required")
                .AddText("Please log out to complete software updates.")
                .AddButton(new AppNotificationButton("Log Out Now")
                    .AddArgument("action", PowerAction.LogOutNowAction)
                    .AddArgument(PowerAction.StampArgument, PowerActionRunner.CurrentStamp))
                .AddButton(new AppNotificationButton("Later")
                    .AddArgument("action", "dismiss"));

            var notification = builder.BuildNotification();
            notification.ExpiresOnReboot = true;
            AppNotificationManager.Default.Show(notification);

            _logger?.LogDebug("Showed logout required notification");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show logout required notification");
        }
    }

    /// <inheritdoc />
    public void ClearAllNotifications()
    {
        try
        {
            AppNotificationManager.Default.RemoveAllAsync().GetAwaiter().GetResult();
            _logger?.LogDebug("Cleared all notifications");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to clear notifications");
        }
    }

    /// <summary>
    /// Unregister notification manager on shutdown
    /// </summary>
    public void Shutdown()
    {
        try
        {
            AppNotificationManager.Default.Unregister();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to unregister notification manager");
        }
    }
}
