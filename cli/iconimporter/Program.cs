using System.CommandLine;
using System.Runtime.Versioning;
using Cimian.CLI.Iconimporter.Services;
using Cimian.Core;
using Cimian.Core.Services;

[assembly: SupportedOSPlatform("windows")]

namespace Cimian.CLI.Iconimporter;

class Program
{
    private const string Version = "2.0.0";

    static async Task<int> Main(string[] args)
    {
        return await CreateRootCommand().Parse(args).InvokeAsync();
    }

    /// <summary>
    /// The command line: every option and argument, and the action it runs.
    /// Built separately so tests can parse a line without running anything.
    /// </summary>
    internal static RootCommand CreateRootCommand()
    {
        var rootCommand = new RootCommand("iconimporter - Cimian Icon Importer")
        {
            Description = "Extract icons from the installers in a Cimian repo into its icons folder"
        };

        var repoPathArgument = new Argument<string?>("repo-path")
        {
            Description = "Path to the Cimian repo. If empty, uses config.",
            Arity = ArgumentArity.ZeroOrOne
        };

        var repoPathOption = new Option<string?>("--repo_path", "-repo_path", "-r")
        {
            Description = "Path to the Cimian repo, instead of the argument"
        };

        var itemOption = new Option<string[]>("--item", "-i")
        {
            Description = "Only run for the given pkgsinfo item name (repeatable)"
        };

        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Create icons even if there is an existing icon in the repo"
        };

        var versionOption = new Option<bool>("-V")
        {
            Description = "Print version and exit"
        };

        rootCommand.Arguments.Add(repoPathArgument);
        rootCommand.Options.Add(repoPathOption);
        rootCommand.Options.Add(itemOption);
        rootCommand.Options.Add(forceOption);
        rootCommand.Options.Add(versionOption);

        rootCommand.SetAction(parseResult =>
        {
            if (parseResult.GetValue(versionOption))
            {
                Console.WriteLine($"iconimporter version {Version}");
                return 0;
            }

            try
            {
                var repoPath = parseResult.GetValue(repoPathOption)
                    ?? parseResult.GetValue(repoPathArgument)
                    ?? RepoPathConfig.ReadFile(CimianPaths.ConfigYaml);
                if (string.IsNullOrWhiteSpace(repoPath))
                {
                    Console.Error.WriteLine("Error: no repo path given, and none set in Config.yaml");
                    return 1;
                }

                var result = new RepoIconImporter().Run(
                    repoPath,
                    parseResult.GetValue(itemOption) ?? [],
                    parseResult.GetValue(forceOption));

                Console.WriteLine();
                Console.WriteLine($"Icons written: {result.Written.Count}, existing: {result.Existing.Count}, " +
                    $"no icon: {result.NoIcon.Count}, failed: {result.Failed.Count}");
                return result.Failed.Count > 0 || result.Unknown.Count > 0 ? 1 : 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        });

        return rootCommand;
    }
}
