using Xunit;
using Cimian.CLI.managedsoftwareupdate.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// How an sbin-installer run is timed and judged: the timeout is in seconds, as it is for
/// every other installer type, and installer.success_codes is honoured.
/// </summary>
public class SbinInstallerOutcomeTests
{
    [Theory]
    [InlineData(45, 45)]
    [InlineData(59, 59)]
    [InlineData(90, 90)]
    [InlineData(3600, 3600)]
    public void Timeout_IsTheConfiguredSeconds(int configured, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), InstallerService.SbinInstallerTimeout(configured));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Timeout_DefaultsToThirtyMinutes(int configured) =>
        Assert.Equal(TimeSpan.FromMinutes(30), InstallerService.SbinInstallerTimeout(configured));

    [Fact]
    public void ZeroExit_IsSuccess() =>
        Assert.True(InstallerService.IsSbinInstallerSuccess(0, null));

    [Fact]
    public void DeclaredSuccessCode_IsSuccess() =>
        Assert.True(InstallerService.IsSbinInstallerSuccess(3010, new[] { 3010, 7 }));

    [Fact]
    public void UndeclaredNonZeroExit_IsFailure()
    {
        Assert.False(InstallerService.IsSbinInstallerSuccess(1, null));
        Assert.False(InstallerService.IsSbinInstallerSuccess(1, new[] { 3010 }));
    }
}
