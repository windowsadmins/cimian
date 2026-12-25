using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Services;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// Managed Software Center asks the user to quit blocking applications from the
/// list in InstallInfo.yaml, so the engine has to write it there.
/// </summary>
public class InstallInfoBlockingAppsTests
{
    [Fact]
    public void InstallInfoRecordCarriesBlockingApplications()
    {
        var item = UpdateEngine.BuildInstallInfoItem("Editor", new CatalogItem
        {
            Name = "Editor",
            Version = "1.0",
            BlockingApps = ["editor.exe"],
        });

        var yaml = YamlUtils.SerializeInstallInfo(new() { OptionalInstalls = [item] });

        Assert.Contains("blocking_applications:", yaml);
        Assert.Contains("- editor.exe", yaml);
    }

    [Fact]
    public void InstallInfoRecordOmitsAnEmptyList()
    {
        var item = UpdateEngine.BuildInstallInfoItem("Editor", new CatalogItem { Name = "Editor" });

        var yaml = YamlUtils.SerializeInstallInfo(new() { OptionalInstalls = [item] });

        Assert.DoesNotContain("blocking_applications", yaml);
    }
}
