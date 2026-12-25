using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// A whole run works in %ProgramData%\ManagedInstalls and clears its cached manifests and
/// catalogs, so it only happens on a throwaway CI runner, never on a machine someone manages.
/// </summary>
public sealed class CiRunnerFactAttribute : FactAttribute
{
    public CiRunnerFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Skip = "Runs a whole update session against ProgramData; CI runners only";
    }
}

[Collection(ConsoleOutputCollection.Name)]
public class PostflightFullRunTests
{
    [CiRunnerFact]
    public async Task ACheckOnlyRunCallsPostflightOnceAfterItsReportsAreWritten()
    {
        var manifest = Path.Combine(Path.GetTempPath(), $"postflight-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(manifest, "name: postflight-full-run\nmanaged_installs: []\n");
        var installInfo = Path.Combine(CimianPaths.ManagedInstallsRoot, "InstallInfo.yaml");
        var started = DateTime.UtcNow.AddSeconds(-2);
        var calls = 0;
        var installInfoWritten = false;
        try
        {
            var engine = new UpdateEngine(new CimianConfig { NoPreflight = true });
            engine.PostflightRunner = _ =>
            {
                calls++;
                installInfoWritten = File.Exists(installInfo) && File.GetLastWriteTimeUtc(installInfo) >= started;
                return Task.FromResult((true, ""));
            };

            var exitCode = await engine.RunAsync(checkOnly: true, skipPreflight: true, localManifest: manifest);

            Assert.Equal(0, exitCode);
            Assert.Equal(1, calls);
            Assert.True(installInfoWritten, "postflight ran before InstallInfo.yaml was written");
        }
        finally
        {
            File.Delete(manifest);
        }
    }
}
