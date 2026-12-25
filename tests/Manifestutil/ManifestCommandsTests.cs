using Xunit;
using Cimian.CLI.Manifestutil.Services;

namespace Cimian.Tests.Manifestutil;

/// <summary>The repo commands manifestutil shares with Munki's.</summary>
public class ManifestCommandsTests : IDisposable
{
    private readonly string _repo;
    private readonly string _manifests;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly ManifestCommands _commands;

    public ManifestCommandsTests()
    {
        _repo = Path.Combine(Path.GetTempPath(), $"manifestcommands_{Guid.NewGuid():N}");
        _manifests = Path.Combine(_repo, "manifests");
        Directory.CreateDirectory(_manifests);
        Directory.CreateDirectory(Path.Combine(_repo, "catalogs"));
        File.WriteAllText(Path.Combine(_repo, "catalogs", "All.yaml"), "items:\n- name: Zed\n- name: Alpha\n- name: Alpha\n");
        Write("base", "name: base\nmanaged_installs:\n- Alpha\n");
        Write("site", "# site notes\nname: site\nincluded_manifests:\n- base\ncatalogs:\n- Production\nconditional_items:\n- condition: arch == \"x64\"\n  managed_installs:\n  - Zed\n");
        _commands = new ManifestCommands(_repo, _out, _error);
    }

    public void Dispose() => Directory.Delete(_repo, true);

    private string PathOf(string name) => Path.Combine(_manifests, name + ".yaml");

    private void Write(string name, string yaml)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
        File.WriteAllText(PathOf(name), yaml);
    }

    private string Read(string name) => File.ReadAllText(PathOf(name));

    [Fact]
    public void Display_ExpandsIncludesAndEndsCircles()
    {
        Write("base", "name: base\nincluded_manifests:\n- site\nmanaged_installs:\n- Alpha\n");

        Assert.Equal(0, _commands.Display("site", expandIncludes: true));

        Assert.Contains("Alpha", _out.ToString());
        Assert.Contains("Zed", _out.ToString());
    }

    [Fact]
    public void ListCatalogItems_PrintsEachNameOnceSorted()
    {
        Assert.Equal(0, _commands.ListCatalogItems("All"));
        Assert.Equal(["Alpha", "Zed"], _out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        Assert.True(_commands.InCatalogs("alpha"));
        Assert.False(_commands.InCatalogs("Missing"));
    }

    [Fact]
    public void Find_SearchesConditionalItems()
    {
        Assert.Equal(0, _commands.Find("zed"));
        Assert.Contains("site: conditional_items[0].managed_installs: Zed", _out.ToString());
    }

    [Fact]
    public void Copy_RetitlesAndKeepsComments()
    {
        Assert.Equal(0, _commands.Copy("site", "labs/room"));

        Assert.Contains("name: room", Read("labs/room"));
        Assert.Contains("# site notes", Read("labs/room"));
        Assert.Equal(1, _commands.Copy("site", "base"));
        Assert.Contains("- Alpha", Read("base"));
    }

    [Fact]
    public void RenameAndDelete_WarnAboutIncluders()
    {
        Assert.Equal(0, _commands.Rename("base", "common"));
        Assert.Contains("Warning: site still includes base", _out.ToString());
        Assert.False(File.Exists(PathOf("base")));
        Assert.Equal(0, _commands.Delete("common"));
        Assert.False(File.Exists(PathOf("common")));
    }

    [Fact]
    public void Names_CannotLeaveTheManifestsFolder()
    {
        Assert.Equal(1, _commands.Delete("../catalogs/All"));
        Assert.Equal(1, _commands.Copy("site", "../outside"));
        Assert.True(File.Exists(Path.Combine(_repo, "catalogs", "All.yaml")));
        Assert.False(File.Exists(Path.Combine(_repo, "outside.yaml")));
    }

    [Fact]
    public void CatalogsAndIncludes_AreAddedAndRemoved()
    {
        Assert.Equal(0, _commands.AddCatalog("base", "All"));
        Assert.Contains("All", Read("base"));
        Assert.Equal(0, _commands.RemoveCatalog("base", "all"));
        Assert.DoesNotContain("catalogs", Read("base"));

        Assert.Equal(1, _commands.AddIncludedManifest("base", "nothing"));
        Assert.Equal(1, _commands.AddIncludedManifest("base", "base"));
        Assert.Equal(0, _commands.RemoveIncludedManifest("site", "base.yaml"));
        Assert.DoesNotContain("included_manifests", Read("site"));
        Assert.Contains("conditional_items", Read("site"));
    }

    [Fact]
    public void MoveInstallToUninstall_MovesOnlyAnInstalledItem()
    {
        Assert.Equal(0, _commands.MoveInstallToUninstall("base", "alpha"));
        Assert.Contains("managed_uninstalls", Read("base"));
        Assert.DoesNotContain("managed_installs", Read("base"));
        Assert.Equal(1, _commands.MoveInstallToUninstall("base", "alpha"));
    }

    [Fact]
    public void CommandLine_RefusesTwoCommands()
    {
        var root = Cimian.CLI.Manifestutil.Program.CreateRootCommand();
        Assert.Equal(1, root.Parse(["--find", "a", "--list-catalogs"]).Invoke());
    }
}
