namespace Cimian.GUI.ManagedSoftwareCenter.Services;

/// <summary>
/// What is asked or said before a removal is queued. What goes with the item, and whether the
/// removal is refused, is decided by managedsoftwareupdate and read from InstallInfo.yaml.
/// </summary>
public static class RemovalPrompt
{
    public const string ConfirmButton = "Remove";

    public const string CancelButton = "Cancel";

    /// <summary>Whether the removal is to be queued.</summary>
    /// <param name="confirm">Shows title, message, confirm label and cancel label; true to go on.</param>
    /// <param name="inform">Shows a title and message with nothing to confirm.</param>
    public static Task<bool> ConfirmAsync(
        string name,
        IReadOnlyList<string>? alsoRemoves,
        bool blocked,
        IReadOnlyList<string>? neededBy,
        Func<string, string, string, string, Task<bool>> confirm,
        Func<string, string, Task> inform)
    {
        if (blocked) return RefuseAsync(name, neededBy, inform);
        if (alsoRemoves is not { Count: > 0 }) return Task.FromResult(true);

        return confirm(
            $"Remove {name}?",
            $"These items are also removed, because they depend on {name}:\n\n{List(alsoRemoves)}",
            ConfirmButton,
            CancelButton);
    }

    private static async Task<bool> RefuseAsync(string name, IReadOnlyList<string>? neededBy,
        Func<string, string, Task> inform)
    {
        await inform(
            $"{name} Cannot Be Removed",
            neededBy is { Count: > 0 }
                ? $"It is needed by:\n\n{List(neededBy)}"
                : "It is required on this device.");
        return false;
    }

    private static string List(IReadOnlyList<string> names) => string.Join("\n", names);
}
