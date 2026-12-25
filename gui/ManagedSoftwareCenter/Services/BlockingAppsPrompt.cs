namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// The wording of the dialog shown when an item's blocking applications are open.
/// </summary>
public static class BlockingAppsPrompt
{
    public const string Title = "Blocking Applications Running";

    public const string ConfirmButton = "Install Later";

    public const string CancelButton = "Cancel";

    public static string Message(IEnumerable<string> runningApps) =>
        $"Please quit the following applications before installing:\n\n{string.Join(", ", runningApps)}\n\n" +
        "The install waits while they are open. Choose Install Later to keep the request, " +
        "and it installs on a later update run after you quit them.";
}
