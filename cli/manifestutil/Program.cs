using System.CommandLine;
using Cimian.CLI.Manifestutil.Services;
using Cimian.Core;

namespace Cimian.CLI.Manifestutil;

class Program
{
    private const string Version = "2.0.0";
    private static readonly string DefaultConfigPath = CimianPaths.ConfigYaml;

    static async Task<int> Main(string[] args)
    {
        return await CreateRootCommand().Parse(args).InvokeAsync();
    }

    /// <summary>
    /// The command line: every command, option and argument, and the action each runs.
    /// Built separately so tests can parse a line without running anything.
    /// </summary>
    internal static RootCommand CreateRootCommand()
    {
        var rootCommand = new RootCommand("manifestutil - Cimian Manifest Utility")
        {
            Description = "Manage package deployment manifests and self-service requests"
        };

        // Options
        var listManifestsOption = new Option<bool>("--list-manifests", "-l")
        {
            Description = "List available manifests"
        };

        var newManifestOption = new Option<string?>("--new-manifest", "-n")
        {
            Description = "Create a new manifest with the specified name"
        };

        var addPackageOption = new Option<string?>("--add-pkg", "-a")
        {
            Description = "Package to add to manifest"
        };

        var removePackageOption = new Option<string?>("--remove-pkg", "-r")
        {
            Description = "Package to remove from manifest"
        };

        var sectionOption = new Option<string>("--section", "-s")
        {
            Description = "Manifest section (managed_installs, managed_uninstalls, managed_updates, optional_installs, default_installs, featured_items)",
            DefaultValueFactory = _ => "managed_installs"
        };

        var manifestOption = new Option<string?>("--manifest", "-m")
        {
            Description = "Manifest name to operate on (without .yaml extension)"
        };

        var selfServiceRequestOption = new Option<string?>("--selfservice-request")
        {
            Description = "Add package to self-service manifest for installation"
        };

        var selfServiceRemoveOption = new Option<string?>("--selfservice-remove")
        {
            Description = "Remove package from self-service manifest"
        };

        var configOption = new Option<string>("--config", "-c")
        {
            Description = "Path to Cimian config file",
            DefaultValueFactory = _ => DefaultConfigPath
        };

        var versionOption = new Option<bool>("-V")
        {
            Description = "Print the version and exit"
        };

        // The rest of Munki manifestutil's repo commands. One runs per invocation.
        Option<string?> Text(string name, string description, params string[] aliases) =>
            new(name, aliases) { Description = description };

        var displayOption = Text("--display-manifest", "Print a manifest", "-d");
        var expandOption = new Option<bool>("--expand-includes") { Description = "With --display-manifest, print included manifests in place" };
        var findOption = Text("--find", "Search every manifest for text");
        var listCatalogsOption = new Option<bool>("--list-catalogs") { Description = "List the repo's catalogs" };
        var listItemsOption = Text("--list-catalog-items", "List the items in a catalog");
        var copyOption = Text("--copy-manifest", "Copy a manifest to --new-name");
        var renameOption = Text("--rename-manifest", "Rename a manifest to --new-name");
        var newNameOption = Text("--new-name", "Name for --copy-manifest or --rename-manifest");
        var deleteOption = Text("--delete-manifest", "Delete a manifest");
        var addCatalogOption = Text("--add-catalog", "Catalog to add to --manifest");
        var removeCatalogOption = Text("--remove-catalog", "Catalog to remove from --manifest");
        var addIncludeOption = Text("--add-included-manifest", "Included manifest to add to --manifest");
        var removeIncludeOption = Text("--remove-included-manifest", "Included manifest to remove from --manifest");
        var moveOption = Text("--move-install-to-uninstall", "Package to move from managed_installs to managed_uninstalls in --manifest");

        Option<string?>[] repoCommands =
        [
            displayOption, findOption, listItemsOption, copyOption, renameOption, deleteOption,
            addCatalogOption, removeCatalogOption, addIncludeOption, removeIncludeOption, moveOption
        ];

        foreach (var option in repoCommands)
            rootCommand.Options.Add(option);
        rootCommand.Options.Add(expandOption);
        rootCommand.Options.Add(listCatalogsOption);
        rootCommand.Options.Add(newNameOption);

        rootCommand.Options.Add(listManifestsOption);
        rootCommand.Options.Add(newManifestOption);
        rootCommand.Options.Add(addPackageOption);
        rootCommand.Options.Add(removePackageOption);
        rootCommand.Options.Add(sectionOption);
        rootCommand.Options.Add(manifestOption);
        rootCommand.Options.Add(selfServiceRequestOption);
        rootCommand.Options.Add(selfServiceRemoveOption);
        rootCommand.Options.Add(configOption);
        rootCommand.Options.Add(versionOption);

        rootCommand.SetAction(parseResult =>
        {
            var exitCode = 0;
            var showVersion = parseResult.GetValue(versionOption);
            var listManifests = parseResult.GetValue(listManifestsOption);
            var newManifest = parseResult.GetValue(newManifestOption);
            var addPackage = parseResult.GetValue(addPackageOption);
            var removePackage = parseResult.GetValue(removePackageOption);
            var section = parseResult.GetValue(sectionOption)!;
            var manifestName = parseResult.GetValue(manifestOption);
            var selfServiceRequest = parseResult.GetValue(selfServiceRequestOption);
            var selfServiceRemove = parseResult.GetValue(selfServiceRemoveOption);
            var configPath = parseResult.GetValue(configOption)!;

            try
            {
                var given = repoCommands.Where(o => parseResult.GetValue(o) != null).Select(o => o.Name).ToList();
                if (parseResult.GetValue(listCatalogsOption))
                    given.Add(listCatalogsOption.Name);

                if (given.Count > 0 && !showVersion)
                {
                    if (given.Count > 1)
                        throw new ArgumentException($"One command at a time: {string.Join(", ", given)}");
                    if (addPackage != null || removePackage != null || newManifest != null || listManifests
                        || selfServiceRequest != null || selfServiceRemove != null)
                        throw new ArgumentException($"{given[0]} cannot be combined with another command");

                    var repoPath = new ManifestService().LoadConfig(configPath).RepoPath;
                    if (string.IsNullOrEmpty(repoPath))
                        throw new InvalidOperationException("RepoPath not configured in Config.yaml");

                    var commands = new ManifestCommands(repoPath);
                    string Value(Option<string?> option) => parseResult.GetValue(option) is { Length: > 0 } value
                        ? value
                        : throw new ArgumentException($"{given[0]} needs {option.Name}");

                    return given[0] switch
                    {
                        "--display-manifest" => commands.Display(Value(displayOption), parseResult.GetValue(expandOption)),
                        "--find" => commands.Find(Value(findOption)),
                        "--list-catalogs" => commands.ListCatalogs(),
                        "--list-catalog-items" => commands.ListCatalogItems(Value(listItemsOption)),
                        "--copy-manifest" => commands.Copy(Value(copyOption), Value(newNameOption)),
                        "--rename-manifest" => commands.Rename(Value(renameOption), Value(newNameOption)),
                        "--delete-manifest" => commands.Delete(Value(deleteOption)),
                        "--add-catalog" => commands.AddCatalog(Value(manifestOption), Value(addCatalogOption)),
                        "--remove-catalog" => commands.RemoveCatalog(Value(manifestOption), Value(removeCatalogOption)),
                        "--add-included-manifest" => commands.AddIncludedManifest(Value(manifestOption), Value(addIncludeOption)),
                        "--remove-included-manifest" => commands.RemoveIncludedManifest(Value(manifestOption), Value(removeIncludeOption)),
                        _ => commands.MoveInstallToUninstall(Value(manifestOption), Value(moveOption))
                    };
                }

                exitCode = Run(
                    showVersion, listManifests, newManifest, addPackage, removePackage,
                    section, manifestName, selfServiceRequest, selfServiceRemove, configPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                exitCode = 1;
            }

            return exitCode;
        });

        return rootCommand;
    }

    private static int Run(
        bool showVersion,
        bool listManifests,
        string? newManifest,
        string? addPackage,
        string? removePackage,
        string section,
        string? manifestName,
        string? selfServiceRequest,
        string? selfServiceRemove,
        string configPath)
    {
        // Handle --version
        if (showVersion)
        {
            Console.WriteLine($"manifestutil version {Version}");
            return 0;
        }

        // Handle self-service commands first
        if (!string.IsNullOrEmpty(selfServiceRequest))
        {
            return HandleSelfServiceRequest(selfServiceRequest);
        }

        if (!string.IsNullOrEmpty(selfServiceRemove))
        {
            return HandleSelfServiceRemove(selfServiceRemove);
        }

        // Load config for regular manifest operations
        var manifestService = new ManifestService();
        var config = manifestService.LoadConfig(configPath);

        if (string.IsNullOrEmpty(config.RepoPath))
        {
            Console.Error.WriteLine("Error: RepoPath not configured in Config.yaml");
            return 1;
        }

        var manifestDir = Path.Combine(config.RepoPath, "manifests");

        // List manifests
        if (listManifests)
        {
            return ListManifests(manifestService, manifestDir);
        }

        // Create new manifest
        if (!string.IsNullOrEmpty(newManifest))
        {
            return CreateManifest(manifestService, manifestDir, newManifest);
        }

        // Validate section
        ManifestSection parsedSection;
        try
        {
            parsedSection = ManifestSectionExtensions.Parse(section);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        // Add or remove package from manifest
        if (!string.IsNullOrEmpty(manifestName))
        {
            var manifestFilePath = Path.Combine(manifestDir, manifestName + ".yaml");

            if (!string.IsNullOrEmpty(addPackage))
            {
                return AddPackage(manifestService, manifestFilePath, addPackage, parsedSection, manifestName);
            }

            if (!string.IsNullOrEmpty(removePackage))
            {
                return RemovePackage(manifestService, manifestFilePath, removePackage, parsedSection, manifestName);
            }
        }

        // No action specified - show help hint
        Console.WriteLine("manifestutil - Cimian Manifest Utility");
        Console.WriteLine("Use --help for usage information.");
        return 0;
    }

    private static int HandleSelfServiceRequest(string packageName)
    {
        Console.WriteLine($"Adding package '{packageName}' to self-service manifest...");

        // Same path as Managed Software Center: the request goes to this user's drop file,
        // and managedsoftwareupdate takes it into the protected self-service manifest.
        var selfService = Cimian.Core.Services.SelfServiceManifestService.ForSignedInUser();
        selfService.AddInstallRequestAsync(packageName).GetAwaiter().GetResult();

        Console.WriteLine($"Requested '{packageName}'");
        Console.WriteLine("Package will be processed on next 'managedsoftwareupdate' run.");
        return 0;
    }

    private static int HandleSelfServiceRemove(string packageName)
    {
        Console.WriteLine($"Removing package '{packageName}' from self-service manifest...");

        var selfService = Cimian.Core.Services.SelfServiceManifestService.ForSignedInUser();
        selfService.RemoveRequestAsync(packageName).GetAwaiter().GetResult();

        Console.WriteLine($"Withdrew the request for '{packageName}'");
        Console.WriteLine("This takes effect on next 'managedsoftwareupdate' run.");
        return 0;
    }

    private static int ListManifests(ManifestService service, string manifestDir)
    {
        try
        {
            var manifests = service.ListManifests(manifestDir);
            Console.WriteLine("Available manifests:");
            foreach (var manifest in manifests)
            {
                Console.WriteLine(manifest);
            }
            return 0;
        }
        catch (DirectoryNotFoundException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int CreateManifest(ManifestService service, string manifestDir, string name)
    {
        var manifestFilePath = Path.Combine(manifestDir, name + ".yaml");

        if (File.Exists(manifestFilePath))
        {
            Console.Error.WriteLine($"Error: Manifest '{name}' already exists");
            return 1;
        }

        service.CreateNewManifest(manifestFilePath, name);
        Console.WriteLine($"New manifest created: {manifestFilePath}");
        return 0;
    }

    private static int AddPackage(ManifestService service, string manifestPath, string package, ManifestSection section, string manifestName)
    {
        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"Error: Manifest file not found: {manifestPath}");
            return 1;
        }

        var manifest = service.GetManifest(manifestPath);
        service.AddPackageToManifest(manifest, package, section);
        service.SaveManifest(manifestPath, manifest);

        Console.WriteLine($"Added {package} to {section.ToYamlName()} in {manifestName}");

        // The repo is two levels up from <repo>\manifests\<name>; a manifest in a subfolder is deeper.
        var repoPath = new DirectoryInfo(Path.GetDirectoryName(manifestPath)!);
        while (repoPath != null && !repoPath.Name.Equals("manifests", StringComparison.OrdinalIgnoreCase))
            repoPath = repoPath.Parent;
        if (repoPath?.Parent != null && new ManifestCommands(repoPath.Parent.FullName).InCatalogs(package) == false)
            Console.WriteLine($"Warning: {package} is not in any catalog");

        return 0;
    }

    private static int RemovePackage(ManifestService service, string manifestPath, string package, ManifestSection section, string manifestName)
    {
        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"Error: Manifest file not found: {manifestPath}");
            return 1;
        }

        var manifest = service.GetManifest(manifestPath);
        var removed = service.RemovePackageFromManifest(manifest, package, section);

        if (removed)
        {
            service.SaveManifest(manifestPath, manifest);
            Console.WriteLine($"Removed {package} from {section.ToYamlName()} in {manifestName}");
        }
        else
        {
            Console.WriteLine($"Package {package} was not in {section.ToYamlName()} in {manifestName}");
        }

        return 0;
    }
}
