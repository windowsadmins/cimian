using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// A local-only manifest keeps its conditional items.
/// </summary>
public class DependencyAndConditionFixTests
{
    [Fact]
    public void LocalOnlyManifest_KeepsItsConditionalItems()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cimian-local-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, """
            name: local
            managed_installs:
              - Always
            conditional_items:
              - condition: hostname != 'no-such-host-zz'
                managed_installs:
                  - WhenTrue
              - condition: hostname == 'no-such-host-zz'
                managed_installs:
                  - WhenFalse
            """);
        try
        {
            var names = new ManifestService(new CimianConfig())
                .LoadLocalOnlyManifest(path, requireTrusted: false)
                .Select(i => i.Name)
                .ToList();

            Assert.Contains("Always", names);
            Assert.Contains("WhenTrue", names);
            Assert.DoesNotContain("WhenFalse", names);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
