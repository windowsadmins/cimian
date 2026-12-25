// INotificationService.cs - Interface for Windows toast notifications

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// Service for Windows toast notifications
/// </summary>
public interface INotificationService
{
    /// <summary>
    /// Initialize the notification service
    /// </summary>
    void Initialize();

    /// <summary>
    /// Show notification for available updates
    /// </summary>
    void ShowUpdatesAvailable(int updateCount);

    /// <summary>
    /// Show notification for successful installation
    /// </summary>
    void ShowInstallComplete(string itemName, string displayName);

    /// <summary>
    /// Show notification for failed installation
    /// </summary>
    void ShowInstallFailed(string itemName, string displayName, string? errorMessage = null);

    /// <summary>
    /// Show notification for successful removal
    /// </summary>
    void ShowRemoveComplete(string displayName);

    /// <summary>
    /// Show notification for failed removal
    /// </summary>
    void ShowRemoveFailed(string displayName, string? errorMessage = null);

    /// <summary>
    /// Show notification for required restart
    /// </summary>
    void ShowRestartRequired();

    /// <summary>
    /// Show notification for required logout
    /// </summary>
    void ShowLogoutRequired();

    /// <summary>
    /// Restarts or signs out for a clicked notification button. False when the button
    /// belongs to an earlier boot or sign-in and was ignored.
    /// </summary>
    bool PerformPowerAction(PowerActionKind action, IDictionary<string, string> arguments);

    /// <summary>
    /// Clear all notifications from this app
    /// </summary>
    void ClearAllNotifications();
}
