using Xunit;
using Cimian.CLI.managedsoftwareupdate.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// PkgRequireSignature refuses a .pkg that has no signature, not only one whose signature fails.
/// </summary>
public class RequiredSignatureTests
{
    [Fact]
    public void UnsignedPackage_IsRefusedWhenSignatureIsRequired() =>
        Assert.True(InstallerService.IsMissingRequiredSignature(signatureRequired: true, hasSignature: false));

    [Fact]
    public void SignedPackage_IsNotRefusedHere() =>
        Assert.False(InstallerService.IsMissingRequiredSignature(signatureRequired: true, hasSignature: true));

    [Fact]
    public void UnsignedPackage_IsAllowedWhenSignatureIsNotRequired() =>
        Assert.False(InstallerService.IsMissingRequiredSignature(signatureRequired: false, hasSignature: false));
}
