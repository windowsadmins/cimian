using Cimian.GUI.ManagedSoftwareCenter.Models;
using Cimian.GUI.ManagedSoftwareCenter.Services;
using Moq;
using Xunit;

namespace Cimian.Tests.ManagedSoftwareCenter;

public class InstallResultNotifierTests
{
    private readonly Mock<INotificationService> _notifications = new();
    private readonly InstallResultNotifier _notifier;

    public InstallResultNotifierTests() => _notifier = new InstallResultNotifier(_notifications.Object);

    private void Stage(string item, string stage, string message = "") =>
        _notifier.Observe(new ProgressMessage
        {
            Type = ProgressMessageType.ItemStatus,
            ItemName = item,
            Detail = stage,
            Message = message,
        });

    [Fact]
    public void AnInstalledItemIsAnnouncedOnce()
    {
        Stage("Editor", "installing");
        Stage("Editor", "installed");
        Stage("Editor", "installed");

        _notifications.Verify(n => n.ShowInstallComplete("Editor"), Times.Once);
        Assert.True(_notifier.HasAnnounced);
    }

    [Fact]
    public void AFailedInstallIsAnnouncedWithItsReason()
    {
        Stage("Editor", "installing");
        Stage("Editor", "failed", "Exit code 1603");

        _notifications.Verify(n => n.ShowInstallFailed("Editor", "Exit code 1603"), Times.Once);
        Assert.True(_notifier.HasAnnounced);
    }

    [Fact]
    public void ARemovalIsNotAnnouncedAsAnInstall()
    {
        Stage("Editor", "removing");
        Stage("Editor", "failed", "Exit code 1603");
        Stage("Player", "removing");
        Stage("Player", "removed");

        _notifications.VerifyNoOtherCalls();
        Assert.False(_notifier.HasAnnounced);
    }

    [Fact]
    public void ANewRunAnnouncesAgain()
    {
        Stage("Editor", "installed");
        _notifier.Reset();
        Assert.False(_notifier.HasAnnounced);
        Stage("Editor", "installed");

        _notifications.Verify(n => n.ShowInstallComplete("Editor"), Times.Exactly(2));
    }
}
