using Cimian.Core.Services;
using YamlDotNet.RepresentationModel;

namespace Cimian.CLI.Manifestutil.Services;

/// <summary>
/// The repo commands Munki's manifestutil has beyond adding and removing packages:
/// display, find, copy, rename, delete, catalogs, included manifests and catalog listings.
/// Manifests are named relative to the manifests folder, without the extension.
/// </summary>
public class ManifestCommands
{
    private const string Extension = ".yaml";

    private readonly ManifestService _service = new();
    private readonly string _repoPath;
    private readonly TextWriter _out;
    private readonly TextWriter _error;

    public ManifestCommands(string repoPath, TextWriter? output = null, TextWriter? error = null)
    {
        _repoPath = repoPath;
        _out = output ?? Console.Out;
        _error = error ?? Console.Error;
    }

    private string ManifestDir => Path.Combine(_repoPath, "manifests");

    private string CatalogDir => Path.Combine(_repoPath, "catalogs");

    public int Display(string name, bool expandIncludes)
    {
        if (ExistingPath(name) is not { } path)
            return 1;

        if (!expandIncludes)
        {
            _out.WriteLine(File.ReadAllText(path).TrimEnd());
            return 0;
        }

        var root = Parse(path);
        if (root == null)
            return Fail($"Manifest is empty: {name}");

        Expand(root, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Clean(name) });
        _out.WriteLine(YamlUtils.Serializer.Serialize(root).TrimEnd());
        return 0;
    }

    // Each included manifest's contents go under its name. One already shown is left as
    // a name, which also ends a circle of includes.
    private void Expand(YamlMappingNode manifest, HashSet<string> seen)
    {
        if (Child(manifest, "included_manifests") is not YamlSequenceNode includes)
            return;

        for (var i = 0; i < includes.Children.Count; i++)
        {
            if (includes.Children[i] is not YamlScalarNode { Value: { } include })
                continue;

            var name = Clean(include);
            if (PathFor(name) is not { } path || !File.Exists(path) || !seen.Add(name) || Parse(path) is not { } child)
                continue;

            Expand(child, seen);
            var entry = new YamlMappingNode();
            entry.Add(include, child);
            includes.Children[i] = entry;
        }
    }

    public int ListCatalogs()
    {
        if (!Directory.Exists(CatalogDir))
            return Fail($"Catalog directory not found: {CatalogDir}");

        foreach (var file in Directory.GetFiles(CatalogDir, "*" + Extension).Order(StringComparer.OrdinalIgnoreCase))
            _out.WriteLine(Path.GetFileNameWithoutExtension(file));
        return 0;
    }

    public int ListCatalogItems(string catalog)
    {
        var path = Path.Combine(CatalogDir, catalog + Extension);
        if (!File.Exists(path))
            return Fail($"Catalog not found: {catalog}");

        foreach (var name in CatalogItemNames(path).Order(StringComparer.OrdinalIgnoreCase))
            _out.WriteLine(name);
        return 0;
    }

    /// <summary>
    /// Whether any catalog has the item. Null when the repo has no All catalog to ask,
    /// because makecatalogs has not run.
    /// </summary>
    public bool? InCatalogs(string package)
    {
        var all = Path.Combine(CatalogDir, "All" + Extension);
        if (!File.Exists(all))
            return null;

        try
        {
            return CatalogItemNames(all).Contains(package);
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }
    }

    private static HashSet<string> CatalogItemNames(string path)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Parse(path) is { } root && Child(root, "items") is YamlSequenceNode items)
        {
            foreach (var item in items.Children.OfType<YamlMappingNode>())
            {
                if (Child(item, "name") is YamlScalarNode { Value: { Length: > 0 } name })
                    names.Add(name);
            }
        }

        return names;
    }

    public int Find(string text)
    {
        if (!Directory.Exists(ManifestDir))
            return Fail($"Manifest directory not found: {ManifestDir}");

        var found = 0;
        foreach (var (name, root) in AllManifests())
        {
            foreach (var (key, value) in Values(root, ""))
            {
                if (!value.Contains(text, StringComparison.OrdinalIgnoreCase))
                    continue;
                _out.WriteLine($"{name}: {key}: {value}");
                found++;
            }
        }

        _out.WriteLine($"{found} match(es) for '{text}'");
        return 0;
    }

    private static IEnumerable<(string Key, string Value)> Values(YamlNode node, string key)
    {
        switch (node)
        {
            case YamlScalarNode { Value: { } value }:
                yield return (key, value);
                break;
            case YamlMappingNode map:
                foreach (var (childKey, child) in map.Children)
                {
                    var name = (childKey as YamlScalarNode)?.Value ?? "";
                    foreach (var found in Values(child, key.Length == 0 ? name : $"{key}.{name}"))
                        yield return found;
                }

                break;
            case YamlSequenceNode list:
                for (var i = 0; i < list.Children.Count; i++)
                {
                    // Only nested blocks are numbered; a plain list of names keeps its key.
                    var childKey = list.Children[i] is YamlScalarNode ? key : $"{key}[{i}]";
                    foreach (var found in Values(list.Children[i], childKey))
                        yield return found;
                }

                break;
        }
    }

    public int Copy(string name, string newName)
    {
        if (ExistingPath(name) is not { } source || NewPath(newName) is not { } target)
            return 1;

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target);
        Retitle(target, name, newName);
        _out.WriteLine($"Copied {Clean(name)} to {Clean(newName)}");
        return 0;
    }

    public int Rename(string name, string newName)
    {
        if (ExistingPath(name) is not { } source || NewPath(newName) is not { } target)
            return 1;

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(source, target);
        Retitle(target, name, newName);
        _out.WriteLine($"Renamed {Clean(name)} to {Clean(newName)}");
        WarnAboutIncluders(name);
        return 0;
    }

    public int Delete(string name)
    {
        if (ExistingPath(name) is not { } path)
            return 1;

        File.Delete(path);
        _out.WriteLine($"Deleted {Clean(name)}");
        WarnAboutIncluders(name);
        return 0;
    }

    // A name: line that repeated the old file name follows the file. Only that line
    // changes, so comments stay.
    private static void Retitle(string path, string oldName, string newName)
    {
        var text = File.ReadAllText(path);
        var changed = text;
        foreach (var old in new[] { Clean(oldName), Path.GetFileName(Clean(oldName)) }.Distinct())
        {
            var replacement = old.Contains('/') ? Clean(newName) : Path.GetFileName(Clean(newName));
            changed = System.Text.RegularExpressions.Regex.Replace(
                changed,
                $@"^(name:[ \t]*)(['""]?){System.Text.RegularExpressions.Regex.Escape(old)}\2(?=[ \t]*\r?$)",
                m => m.Groups[1].Value + m.Groups[2].Value + replacement + m.Groups[2].Value,
                System.Text.RegularExpressions.RegexOptions.Multiline);
        }

        if (changed != text)
            File.WriteAllText(path, changed);
    }

    private void WarnAboutIncluders(string name)
    {
        var target = Clean(name);
        foreach (var (manifest, root) in AllManifests())
        {
            if (Values(root, "").Any(v => v.Key.EndsWith("included_manifests", StringComparison.Ordinal)
                                          && Clean(v.Value).Equals(target, StringComparison.OrdinalIgnoreCase)))
            {
                _out.WriteLine($"Warning: {manifest} still includes {target}");
            }
        }
    }

    public int AddCatalog(string manifest, string catalog)
    {
        if (ExistingPath(manifest) is not { } path)
            return 1;

        if (Directory.Exists(CatalogDir) && !File.Exists(Path.Combine(CatalogDir, catalog + Extension)))
            _out.WriteLine($"Warning: there is no catalog named {catalog}");

        var model = _service.GetManifest(path);
        model.Catalogs ??= [];
        return Add(path, model, model.Catalogs, catalog, "catalogs", manifest);
    }

    public int RemoveCatalog(string manifest, string catalog)
    {
        if (ExistingPath(manifest) is not { } path)
            return 1;

        var model = _service.GetManifest(path);
        return Remove(path, model, model.Catalogs, catalog, "catalogs", manifest);
    }

    public int AddIncludedManifest(string manifest, string included)
    {
        if (ExistingPath(manifest) is not { } path || ExistingPath(included) is null)
            return 1;

        if (Clean(included).Equals(Clean(manifest), StringComparison.OrdinalIgnoreCase))
            return Fail("A manifest cannot include itself");

        var model = _service.GetManifest(path);
        model.IncludedManifests ??= [];
        return Add(path, model, model.IncludedManifests, Clean(included), "included_manifests", manifest);
    }

    public int RemoveIncludedManifest(string manifest, string included)
    {
        if (ExistingPath(manifest) is not { } path)
            return 1;

        var model = _service.GetManifest(path);
        var entry = model.IncludedManifests?.FirstOrDefault(i => Clean(i).Equals(Clean(included), StringComparison.OrdinalIgnoreCase));
        return Remove(path, model, model.IncludedManifests, entry ?? included, "included_manifests", manifest);
    }

    public int MoveInstallToUninstall(string manifest, string package)
    {
        if (ExistingPath(manifest) is not { } path)
            return 1;

        var model = _service.GetManifest(path);
        if (!_service.RemovePackageFromManifest(model, package, ManifestSection.ManagedInstalls))
            return Fail($"Package {package} is not in managed_installs in {manifest}");

        _service.AddPackageToManifest(model, package, ManifestSection.ManagedUninstalls);
        _service.SaveManifest(path, model);
        _out.WriteLine($"Moved {package} from managed_installs to managed_uninstalls in {manifest}");
        return 0;
    }

    private int Add(string path, Models.PackageManifest model, List<string> list, string value, string key, string manifest)
    {
        if (list.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            _out.WriteLine($"{value} is already in {key} in {manifest}");
            return 0;
        }

        list.Add(value);
        _service.SaveManifest(path, model);
        _out.WriteLine($"Added {value} to {key} in {manifest}");
        return 0;
    }

    private int Remove(string path, Models.PackageManifest model, List<string>? list, string value, string key, string manifest)
    {
        var item = list?.FirstOrDefault(i => i.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (item == null)
        {
            _out.WriteLine($"{value} was not in {key} in {manifest}");
            return 0;
        }

        list!.Remove(item);
        _service.SaveManifest(path, model);
        _out.WriteLine($"Removed {item} from {key} in {manifest}");
        return 0;
    }

    private static string Clean(string name)
    {
        var clean = name.Trim().Replace('\\', '/');
        return clean.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? clean[..^Extension.Length] : clean;
    }

    // Null for a name that points outside the manifests folder.
    private string? PathFor(string name)
    {
        var root = Path.GetFullPath(ManifestDir) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, Clean(name) + Extension));
        return Clean(name).Length > 0 && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private string? ExistingPath(string name)
    {
        if (PathFor(name) is { } path && File.Exists(path))
            return path;

        Fail($"Manifest not found: {name}");
        return null;
    }

    private string? NewPath(string name)
    {
        if (PathFor(name) is not { } path)
            Fail($"Not a manifest name: {name}");
        else if (File.Exists(path))
            Fail($"Manifest '{name}' already exists");
        else
            return path;

        return null;
    }

    private IEnumerable<(string Name, YamlMappingNode Root)> AllManifests()
    {
        var files = Directory.EnumerateFiles(ManifestDir, "*" + Extension, SearchOption.AllDirectories)
            .Select(file => (File: file, Name: Clean(Path.GetRelativePath(ManifestDir, file))))
            .Where(f => !f.Name.Split('/').Any(part => part.StartsWith('.')))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var (file, name) in files)
        {
            YamlMappingNode? root;
            try
            {
                root = Parse(file);
            }
            catch (YamlDotNet.Core.YamlException ex)
            {
                _error.WriteLine($"Warning: cannot read {name}: {ex.Message}");
                continue;
            }

            if (root != null)
                yield return (name, root);
        }
    }

    private static YamlMappingNode? Parse(string path)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(path)));
        return stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode : null;
    }

    private static YamlNode? Child(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private int Fail(string message)
    {
        _error.WriteLine($"Error: {message}");
        return 1;
    }
}
