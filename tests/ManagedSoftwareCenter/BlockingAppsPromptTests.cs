using Cimian.GUI.ManagedSoftwareCenter.Services;
using Xunit;

namespace Cimian.Tests.ManagedSoftwareCenter;

public class BlockingAppsPromptTests
{
    [Fact]
    public void TheButtonSaysTheInstallWaitsForALaterRun()
    {
        var message = BlockingAppsPrompt.Message(["editor.exe", "player.exe"]);

        Assert.Equal("Install Later", BlockingAppsPrompt.ConfirmButton);
        Assert.Contains("editor.exe, player.exe", message);
        Assert.Contains("later update run", message);
    }
}
