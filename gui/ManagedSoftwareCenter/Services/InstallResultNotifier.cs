using Cimian.GUI.ManagedSoftwareCenter.Models;

namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// Turns the engine's per-item stages into install notifications. Only runs started
/// from Managed Software Center report to it, so background runs stay quiet.
/// </summary>
public sealed class InstallResultNotifier(INotificationService notifications)
{
    private readonly HashSet<string> _removals = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once this run has announced an install, successful or not.</summary>
    public bool HasAnnounced => _announced.Count > 0;

    /// <summary>Forgets the previous run.</summary>
    public void Reset()
    {
        _removals.Clear();
        _announced.Clear();
    }

    public void Observe(ProgressMessage message)
    {
        if (message.Type != ProgressMessageType.ItemStatus || string.IsNullOrEmpty(message.ItemName))
            return;

        var item = message.ItemName;
        switch (message.Detail)
        {
            case "removing":
                _removals.Add(item);
                break;

            case "installed" when _announced.Add(item):
                notifications.ShowInstallComplete(item);
                break;

            case "failed" when !_removals.Contains(item) && _announced.Add(item):
                notifications.ShowInstallFailed(item, message.Message);
                break;
        }
    }
}
