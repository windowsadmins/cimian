using System;
using System.Collections.Generic;
using Cimian.GUI.ManagedSoftwareCenter.Services;
using Xunit;

namespace Cimian.Tests.GUI;

public class PowerActionTests
{
    private static Dictionary<string, string> Clicked(string action, string? stamp = null)
    {
        var arguments = new Dictionary<string, string> { ["action"] = action };
        if (stamp is not null)
            arguments[PowerAction.StampArgument] = stamp;
        return arguments;
    }

    [Theory]
    [InlineData(PowerAction.RestartNowAction, PowerActionKind.Restart)]
    [InlineData(PowerAction.LogOutNowAction, PowerActionKind.LogOut)]
    public void For_ReadsTheTwoButtons(string action, PowerActionKind expected)
    {
        Assert.Equal(expected, PowerAction.For(Clicked(action)));
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("restartLater")]
    [InlineData("logout")]
    [InlineData("dismiss")]
    [InlineData("viewUpdates")]
    public void For_LeavesEveryOtherClickAlone(string action)
    {
        Assert.Null(PowerAction.For(Clicked(action)));
    }

    [Theory]
    [InlineData(PowerActionKind.Restart, "/r /t 0")]
    [InlineData(PowerActionKind.LogOut, "/l")]
    public void ShutdownArguments_NeverForce(PowerActionKind action, string expected)
    {
        var arguments = PowerAction.ShutdownArguments(action);

        Assert.Equal(expected, arguments);
        Assert.DoesNotContain("/f", arguments);
    }

    [Fact]
    public void IsCurrent_HoldsWithinTheSameBootAndSession()
    {
        var clicked = Clicked(PowerAction.RestartNowAction, PowerAction.Stamp(1_000_000, 2));

        Assert.True(PowerAction.IsCurrent(clicked, 1_000_000, 2));
        Assert.True(PowerAction.IsCurrent(clicked, 1_000_060, 2));
    }

    [Theory]
    [InlineData(1_003_600, 2)]
    [InlineData(1_000_000, 3)]
    public void IsCurrent_FailsAfterARestartOrANewSignIn(long boot, int session)
    {
        var clicked = Clicked(PowerAction.RestartNowAction, PowerAction.Stamp(1_000_000, 2));

        Assert.False(PowerAction.IsCurrent(clicked, boot, session));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense")]
    public void IsCurrent_FailsWithoutAReadableStamp(string? stamp)
    {
        Assert.False(PowerAction.IsCurrent(Clicked(PowerAction.RestartNowAction, stamp), 1_000_000, 2));
    }
}
