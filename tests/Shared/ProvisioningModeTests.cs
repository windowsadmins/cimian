using Cimian.Core.Services;
using Xunit;

namespace Cimian.Tests.Shared;

/// <summary>
/// Provisioning mode lifts install_window while a device is being built, and must end
/// on its own: once the device converges, or after <see cref="ProvisioningMode.MaxAge"/>.
/// </summary>
public class ProvisioningModeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cimian-prov-" + Guid.NewGuid().ToString("N"));
    private string FlagPath => Path.Combine(_dir, ".cimian.provisioning");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void NoFlag_IsNotActive()
    {
        Assert.False(ProvisioningMode.IsActive(FlagPath, DateTime.UtcNow, out var setAt));
        Assert.Null(setAt);
    }

    [Fact]
    public void FreshFlag_IsActive()
    {
        var now = DateTime.UtcNow;
        ProvisioningMode.Enable(FlagPath, now);
        Assert.True(ProvisioningMode.IsActive(FlagPath, now.AddHours(30), out _));
    }

    [Fact]
    public void ExpiredFlag_IsNotActive_ButReportsWhenSet()
    {
        var setAt = DateTime.UtcNow.AddDays(-8);
        ProvisioningMode.Enable(FlagPath, setAt);
        Assert.False(ProvisioningMode.IsActive(FlagPath, DateTime.UtcNow, out var reported));
        Assert.NotNull(reported);
    }

    [Fact]
    public void Clear_RemovesFlag()
    {
        ProvisioningMode.Enable(FlagPath, DateTime.UtcNow);
        Assert.True(ProvisioningMode.Clear(FlagPath));
        Assert.False(File.Exists(FlagPath));
        Assert.False(ProvisioningMode.Clear(FlagPath));
    }

    [Fact]
    public void Converged_WhenNothingDeferredOrFailedAndManifestUnchanged()
    {
        Assert.True(ProvisioningMode.HasConverged("Shared/Lab/A101", "shared/lab/a101", 0, true));
    }

    [Fact]
    public void NotConverged_WhenManifestSwitchedDuringRun()
    {
        // The provisioning manifest's enrollment item flips ClientIdentifier to the
        // production manifest mid-run; that manifest has not been installed yet.
        Assert.False(ProvisioningMode.HasConverged("ProvisioningStaff", "Staff/IT", 0, true));
    }

    [Fact]
    public void NotConverged_WhenItemsDeferred()
    {
        Assert.False(ProvisioningMode.HasConverged("Shared/Lab/A101", "Shared/Lab/A101", 2, true));
    }

    [Fact]
    public void NotConverged_WhenItemsFailed()
    {
        Assert.False(ProvisioningMode.HasConverged("Shared/Lab/A101", "Shared/Lab/A101", 0, false));
    }
}
