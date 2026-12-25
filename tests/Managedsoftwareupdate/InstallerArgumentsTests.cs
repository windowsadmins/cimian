using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.Core.Services;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

public class InstallerArgumentsTests
{
    private static InstallerInfo Parse(string yaml) => YamlUtils.Deserializer.Deserialize<InstallerInfo>(yaml);

    [Fact]
    public void ArgumentsIsReadWhenArgsIsAbsent()
    {
        Assert.Equal(new[] { "/qn", "/norestart" }, Parse("arguments: [/qn, /norestart]").GetAllArgs());
    }

    [Fact]
    public void ArgsWinsOverArguments()
    {
        Assert.Equal(new[] { "/qn" }, Parse("args: [/qn]\narguments: [/passive]").GetAllArgs());
    }
}
