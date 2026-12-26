using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.CLI.managedsoftwareupdate.Services;

/// <summary>
/// Whether an item is on the machine, the version found, and why that could not be told.
/// </summary>
internal sealed record InstalledEvidence(bool Installed, string? Version = null, string? Error = null);

/// <summary>
/// One removal of a plan. Reason is null for an item the run asked to remove.
/// WaitsFor names the removals that have to succeed before this one is attempted.
/// </summary>
internal sealed class PlannedRemoval(CatalogItem item, string? reason, string? reasonCode)
{
    public CatalogItem Item { get; } = item;
    public string? Reason { get; } = reason;
    public string? ReasonCode { get; } = reasonCode;
    public List<string> WaitsFor { get; } = new();
}

/// <summary>
/// Works out what else goes when an item is removed, following Munki 7's processRemoval
/// (updatecheck/analyze.swift): installed items that require it go first, then installed
/// items that are update_for it, then the item. An item held by an install, or required by
/// something installed that cannot be removed, is refused. A failed update does not.
/// Unlike Munki, a refused item takes nothing with it: what was planned for it is withdrawn.
/// </summary>
internal sealed class RemovalPlanner(
    Dictionary<string, CatalogItem> catalog,
    Func<CatalogItem, InstalledEvidence> evidence,
    ISet<string> requested,
    bool requestedOnly = false)
{
    private readonly Dictionary<string, PlannedRemoval> _planned = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _visiting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The removals in the order they are to be made.</summary>
    public List<PlannedRemoval> Removals { get; } = new();

    /// <summary>Items that are not removed, with the reason.</summary>
    public Dictionary<string, string> Refusals { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For an item refused because of a dependent, that dependent.</summary>
    public Dictionary<string, CatalogItem> Blockers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="item">The item to remove.</param>
    /// <param name="held">Names that an install holds on this machine.</param>
    public bool Add(CatalogItem item, ISet<string> held) => Visit(item, held, null, null);

    private bool Visit(CatalogItem item, ISet<string> held, string? reason, string? reasonCode)
    {
        if (_planned.ContainsKey(item.Name)) return true;
        if (held.Contains(item.Name))
            return Refuse(item, "it is listed to be installed, or another install requires it");
        // Items that require each other would otherwise send this round and round.
        if (!_visiting.Add(item.Name)) return true;

        try
        {
            if (!item.IsUninstallable())
                return Refuse(item, "it is uninstallable: false, or has no way to be removed");

            var removal = new PlannedRemoval(item, reason, reasonCode);
            var mark = Removals.Count;
            bool Withdraw(CatalogItem blocker, string why)
            {
                Blockers[item.Name] = blocker;
                foreach (var planned in Removals.Skip(mark)) _planned.Remove(planned.Item.Name);
                Removals.RemoveRange(mark, Removals.Count - mark);
                return Refuse(item, why);
            }

            // Without every manifest, what else may go is not known.
            bool Unasked(CatalogItem other) => requestedOnly && !requested.Contains(other.Name);
            const string FetchFailedWhy = "a manifest could not be fetched, so nothing is removed with it until the next run that has them all";

            string? version = null;
            var versionRead = false;
            bool Names(IEnumerable<string>? entries) => entries?.Any(entry => Matches(entry, item, () =>
            {
                if (!versionRead) (version, versionRead) = (evidence(item).Version, true);
                return version;
            })) == true;

            var others = catalog.Values
                .Where(other => !string.Equals(other.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(other => other.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var dependent in others.Where(other => Names(other.Requires)))
            {
                var found = Find(dependent);
                if (found.Error != null)
                    return Withdraw(dependent, $"could not tell whether {dependent.Name}, which requires it, is installed: {found.Error}");
                if (!found.Installed) continue;
                if (StatusService.IsCimianPackage(dependent))
                    return Withdraw(dependent, $"{dependent.Name}, which is Cimian itself, requires it");
                if (Unasked(dependent))
                    return Withdraw(dependent, $"{dependent.Name} requires it, and {FetchFailedWhy}");
                if (!Visit(dependent, held, $"Removed because it requires {item.Name}",
                        Cimian.Core.Models.StatusReasonCode.RemovedDependent))
                    return Withdraw(dependent, $"{dependent.Name} requires it and cannot be removed: {Refusals[dependent.Name]}");
                if (_planned.ContainsKey(dependent.Name)) removal.WaitsFor.Add(dependent.Name);
            }

            foreach (var update in others.Where(other => Names(other.UpdateFor)))
            {
                if (StatusService.IsCimianPackage(update) || !Find(update).Installed) continue;
                if (Unasked(update))
                    return Withdraw(update, $"{update.Name} is an update for it, and {FetchFailedWhy}");
                Visit(update, held, $"Removed because it is an update for {item.Name}",
                    Cimian.Core.Models.StatusReasonCode.RemovedUpdate);
                if (_planned.ContainsKey(update.Name)) removal.WaitsFor.Add(update.Name);
            }

            _planned[item.Name] = removal;
            Refusals.Remove(item.Name);
            Blockers.Remove(item.Name);
            Removals.Add(removal);
            return true;
        }
        finally
        {
            _visiting.Remove(item.Name);
        }
    }

    private InstalledEvidence Find(CatalogItem item) =>
        requested.Contains(item.Name) ? new InstalledEvidence(true)
        // Run-now items are never counted as installed.
        : item.OnDemand ? new InstalledEvidence(false)
        : evidence(item);

    private bool Refuse(CatalogItem item, string why)
    {
        Refusals[item.Name] = why;
        return false;
    }

    /// <summary>
    /// Whether a requires or update_for entry names this item: by name, or by name and the
    /// version being removed.
    /// </summary>
    private static bool Matches(string entry, CatalogItem item, Func<string?> installedVersion)
    {
        if (string.Equals(entry, item.Name, StringComparison.OrdinalIgnoreCase)) return true;

        var (name, version) = CatalogService.SplitNameAndVersion(entry);
        if (!string.Equals(name, item.Name, StringComparison.OrdinalIgnoreCase)) return false;
        if (version.Length == 0 || CatalogService.CompareVersions(version, item.Version) == 0) return true;

        var installed = installedVersion();
        return !string.IsNullOrEmpty(installed) && CatalogService.CompareVersions(version, installed) == 0;
    }
}
