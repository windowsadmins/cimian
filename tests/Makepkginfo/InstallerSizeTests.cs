using Xunit;
using Cimian.CLI.Makepkginfo.Models;
using Cimian.CLI.Makepkginfo.Services;

namespace Cimian.Tests.Makepkginfo;

/// <summary>
/// installer.size is the file's length in bytes: makecatalogs compares it with the file on
/// disk and the client reads it as bytes.
/// </summary>
public class InstallerSizeTests
{
    [Fact]
    public void BuildFromInstaller_WritesTheSizeInBytes()
    {
        var dir = Directory.CreateTempSubdirectory("cimian-size-").FullName;
        try
        {
            var installer = Path.Combine(dir, "ExampleApp-1.0.exe");
            File.WriteAllBytes(installer, new byte[5000]);

            var pkgsinfo = new PkgInfoBuilder().BuildFromInstaller(installer, new PkgsInfoOptions());

            Assert.Equal(5000, pkgsinfo.Installer!.Size);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
