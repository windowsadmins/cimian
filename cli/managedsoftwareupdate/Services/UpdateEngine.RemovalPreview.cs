using Cimian.Core.Models;
using Cimian.CLI.managedsoftwareupdate.Models;
using CatalogItem = Cimian.CLI.managedsoftwareupdate.Models.CatalogItem;

namespace Cimian.CLI.managedsoftwareupdate.Services;

public partial class UpdateEngine
{
    /// <summary>
    /// Says on each installed optional item what a Self Service removal of it would take with
    /// it, or that it would be refused, so Managed Software Center can show that first. It is
    /// the plan <see cref="PlanRemovals"/> would make for that one request.
    /// </summary>
    private void AddRemovalPreviews(
        InstallInfoFile info,
        List<ManifestItem> manifestItems,
        Dictionary<string, CatalogItem> catalogMap)
    {
        var checkedItems = new Dictionary<string, InstalledEvidence>(StringComparer.OrdinalIgnoreCase);
        InstalledEvidence Evidence(CatalogItem item)
        {
            if (!checkedItems.TryGetValue(item.Name, out var found))
                checkedItems[item.Name] = found = _statusService.FindInstalled(item, _config.CachePath);
            return found;
        }

        string DisplayName(string name) =>
            catalogMap.TryGetValue(name.ToLowerInvariant(), out var cat) && !string.IsNullOrEmpty(cat.DisplayName)
                ? cat.DisplayName
                : name;

        var mandatedSeeds = MandatedSeeds(manifestItems);

        foreach (var record in info.OptionalInstalls)
        {
            if (!record.Installed || !record.Uninstallable || record.WillBeRemoved) continue;
            if (!catalogMap.TryGetValue(record.Name.ToLowerInvariant(), out var item)) continue;

            // The removal request takes the place of the user's own request for the item.
            var others = manifestItems
                .Where(m => !string.Equals(m.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var seeds = InstallSeeds(others, catalogMap, Installs)
                .Concat(mandatedSeeds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var held = WithRequirements(seeds, catalogMap);

            var planner = new RemovalPlanner(catalogMap, Evidence,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.Name });
            if (planner.Add(item, held))
            {
                var alsoRemoved = planner.Removals
                    .Where(r => !string.Equals(r.Item.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(r => DisplayName(r.Item.Name))
                    .ToList();
                if (alsoRemoved.Count > 0) record.RemovalAlsoRemoves = alsoRemoved;
                continue;
            }

            var neededBy = new List<string>();
            if (held.Contains(item.Name))
            {
                neededBy.AddRange(seeds.Where(seed =>
                    !string.Equals(seed, item.Name, StringComparison.OrdinalIgnoreCase)
                    && WithRequirements([seed], catalogMap).Contains(item.Name)));
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.Name };
                for (var name = item.Name;
                     planner.Blockers.TryGetValue(name, out var blocker) && seen.Add(blocker.Name);
                     name = blocker.Name)
                    neededBy.Add(blocker.Name);
            }

            record.RemovalBlocked = true;
            if (neededBy.Count > 0) record.RemovalNeededBy = neededBy.Select(DisplayName).ToList();
        }
    }
}
