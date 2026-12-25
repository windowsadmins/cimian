using System.Collections.Concurrent;
using Cimian.GUI.ManagedSoftwareCenter.Models;

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// Turns the engine's per-item stages into install and removal notifications. Only runs started
/// from Managed Software Center report to it, so background runs stay quiet.
/// </summary>
public sealed class InstallResultNotifier(INotificationService notifications)
{
    private readonly HashSet<string> _removals = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);
    // Filled from InstallInfo.yaml updates and read from the progress thread.
    private readonly ConcurrentDictionary<string, string> _displayNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once this run has announced an install or removal, successful or not.</summary>
    public bool HasAnnounced => _announced.Count > 0;

    /// <summary>Forgets the previous run.</summary>
    public void Reset()
    {
        _removals.Clear();
        _announced.Clear();
    }

    /// <summary>Records what to call an item. Kept across runs.</summary>
    public void Remember(string itemName, string? displayName)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
            _displayNames[itemName] = displayName;
    }

    public void Observe(ProgressMessage message)
    {
        if (message.Type != ProgressMessageType.ItemStatus || string.IsNullOrEmpty(message.ItemName))
            return;

        var item = message.ItemName;
        var displayName = _displayNames.GetValueOrDefault(item, item);
        switch (message.Detail)
        {
            case "removing":
                _removals.Add(item);
                break;

            case "installed" when _announced.Add(item):
                notifications.ShowInstallComplete(item, displayName);
                break;

            case "removed" when _announced.Add(item):
                notifications.ShowRemoveComplete(displayName);
                break;

            case "failed" when _announced.Add(item):
                if (_removals.Contains(item))
                    notifications.ShowRemoveFailed(displayName, message.Message);
                else
                    notifications.ShowInstallFailed(item, displayName, message.Message);
                break;
        }
    }
}
