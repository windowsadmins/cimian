using System.Reflection;
using Cimian.CLI.Makecatalogs.Models;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Cimian.CLI.Makecatalogs.Services;

/// <summary>
/// Warns about what a client would silently ignore or misread in a pkgsinfo: a
/// misspelled key, an unrecognised value, or a dependency that names no item. Nothing
/// here changes a catalog or the exit code.
/// </summary>
public static class PkgsInfoChecks
{
    private static readonly string[] RestartActions =
        ["RequireRestart", "RecommendRestart", "RequireLogout", "RecommendLogout", "None"];

    private static readonly string[] InstallerTypes =
        ["msi", "exe", "msix", "appx", "powershell", "ps1", "nupkg", "chocolatey", "nopkg", "script", "pkg"];

    private static readonly string[] UninstallerTypes = ["msi", "exe", "powershell", "ps1", "msix", "appx"];

    private static readonly string[] InstallsTypes = ["file", "directory", "msi", "msix", "appx"];

    private static readonly string[] Architectures = ["x64", "amd64", "x86_64", "x86", "arm64", "arm"];

    // Keys that are read, or written by the Cimian tools, but are not on the model.
    // notes and variables are for admins; supersedes has its own warning.
    private static readonly string[] OtherTopLevelKeys =
    [
        "installer_item_location", "installer_item_hash", "installer_item_size", "installer_type",
        "managed_profiles", "managed_apps", "notes", "variables", "supersedes"
    ];

    public static List<string> Check(IReadOnlyList<PkgsInfo> items)
    {
        var warnings = new List<string>();
        var names = items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in items)
        {
            void Warn(string message) => warnings.Add($"{pkg.FilePath} {message}");

            if (pkg.Source != null)
                CheckKeys(pkg.Source, Warn);

            CheckValue("restart_action", pkg.RestartAction, RestartActions, StringComparison.Ordinal, Warn);
            CheckValue("restart_action_for_uninstall", pkg.RestartActionForUninstall, RestartActions, StringComparison.Ordinal, Warn);
            CheckValue("installer.type", pkg.Installer?.Type, InstallerTypes, StringComparison.OrdinalIgnoreCase, Warn);

            foreach (var uninstaller in pkg.Uninstaller ?? [])
                CheckValue("uninstaller type", uninstaller.Type, UninstallerTypes, StringComparison.OrdinalIgnoreCase, Warn);

            foreach (var architecture in pkg.SupportedArchitectures ?? [])
                CheckValue("supported_architectures entry", architecture, Architectures, StringComparison.OrdinalIgnoreCase, Warn);

            foreach (var entry in pkg.Installs ?? [])
            {
                CheckValue("installs type", entry.Type, InstallsTypes, StringComparison.OrdinalIgnoreCase, Warn);
                if (new[] { entry.Type, entry.Path, entry.ProductCode, entry.UpgradeCode, entry.IdentityName }.All(string.IsNullOrWhiteSpace))
                    Warn("has an installs entry with no type and nothing to identify it; clients treat the item as needing action");
            }

            CheckReferences("requires", pkg.Requires, names, Warn);
            CheckReferences("update_for", pkg.UpdateFor, names, Warn);
        }

        return warnings;
    }

    private static void CheckValue(string key, string? value, string[] known, StringComparison comparison, Action<string> warn)
    {
        if (string.IsNullOrEmpty(value) || known.Any(k => k.Equals(value, comparison)))
            return;

        var match = known.FirstOrDefault(k => Distance(Normalize(k), Normalize(value)) <= (value.Length > 4 ? 2 : 0));
        warn($"has an unrecognised {key} '{value}'" + (match == null ? "" : $" (did you mean '{match}'?)"));
    }

    // An item may be named with a version, as name-1.0 or name--1.0.
    private static void CheckReferences(string key, List<string>? references, HashSet<string> names, Action<string> warn)
    {
        foreach (var reference in references ?? [])
        {
            if (string.IsNullOrWhiteSpace(reference) || names.Contains(reference))
                continue;

            var dash = reference.IndexOf("--", StringComparison.Ordinal);
            if (dash < 0)
                dash = reference.LastIndexOf('-');
            var versioned = dash > 0 && reference[dash..].TrimStart('-') is [var first, ..] && char.IsDigit(first);

            if (!versioned || !names.Contains(reference[..dash]))
                warn($"{key} names '{reference}', which no pkgsinfo provides");
        }
    }

    private static void CheckKeys(YamlMappingNode source, Action<string> warn)
    {
        CheckMapping(source, typeof(PkgsInfo), "", OtherTopLevelKeys, warn);
    }

    private static void CheckMapping(YamlMappingNode map, Type model, string path, string[] others, Action<string> warn)
    {
        var properties = model.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<YamlIgnoreAttribute>() == null)
            .ToDictionary(p => p.GetCustomAttribute<YamlMemberAttribute>()?.Alias ?? p.Name, StringComparer.Ordinal);

        foreach (var (keyNode, value) in map.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key } || (path.Length == 0 && key.StartsWith('_')))
                continue;

            if (model == typeof(Installer) && key == "arguments" &&
                map.Children.TryGetValue(new YamlScalarNode("args"), out var args) &&
                args is YamlSequenceNode { Children.Count: > 0 })
            {
                warn($"has both '{path}args' and '{path}arguments'; clients use args");
            }
            else if (properties.TryGetValue(key, out var property))
            {
                CheckNested(value, property.PropertyType, path + key, warn);
            }
            else if (!others.Contains(key))
            {
                var match = properties.Keys.Concat(others).FirstOrDefault(k => Normalize(k) == Normalize(key))
                    ?? properties.Keys.FirstOrDefault(k => key.Length > 4 && Distance(Normalize(k), Normalize(key)) <= 2);
                warn($"has an unknown key '{path}{key}'" + (match == null ? "" : $" (did you mean '{match}'?)"));
            }
        }
    }

    private static void CheckNested(YamlNode value, Type type, string path, Action<string> warn)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            if (value is YamlSequenceNode list)
            {
                foreach (var item in list.Children)
                    CheckNested(item, type.GetGenericArguments()[0], path, warn);
            }

            return;
        }

        type = Nullable.GetUnderlyingType(type) ?? type;
        if (value is not YamlMappingNode map || type.Namespace != typeof(PkgsInfo).Namespace)
            return;

        // Read by the client, or written by cimiimport, but not on these models.
        string[] others = path switch
        {
            "uninstaller" => ["command"],
            "installs" => ["key_path"],
            _ => []
        };
        CheckMapping(map, type, path + ".", others, warn);
    }

    private static string Normalize(string key) =>
        key.Replace("_", "").Replace("-", "").ToLowerInvariant();

    // Edit distance, for the did-you-mean suggestion.
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }

        return row[b.Length];
    }
}
