using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

public class InstallInfoPathTests
{
    // Managed Software Center runs as the signed-in user and cannot read Config.yaml,
    // so InstallInfo.yaml has to stay where it looks for it wherever the cache goes.
    [Theory]
    [InlineData(@"D:\CimianData\Cache")]
    [InlineData(@"C:\ProgramData\ManagedInstalls\Cache\relocated")]
    public void RelocatedCache_DoesNotMoveInstallInfo(string cachePath)
    {
        var engine = new UpdateEngine(new CimianConfig { CachePath = cachePath });

        Assert.Equal(CimianPaths.InstallInfoYaml, engine.InstallInfoPath);
    }
}
