using Cimian.GUI.ManagedSoftwareCenter.Services;
using Xunit;

namespace Cimian.Tests.ManagedSoftwareCenter;

public class NotificationRouteTests
{
    [Theory]
    [InlineData("viewUpdates", null, "cimian://updates")]
    [InlineData("restart", null, "cimian://updates")]
    [InlineData("viewItem", "Firefox", "cimian://item/Firefox")]
    [InlineData("viewItem", null, "cimian://updates")]
    public void AClickOpensTheRightPage(string action, string? item, string expected)
    {
        var arguments = new Dictionary<string, string> { ["action"] = action };
        if (item != null) arguments["item"] = item;

        Assert.Equal(new Uri(expected), NotificationRoute.For(arguments));
    }

    [Theory]
    [InlineData("Visual Studio Code")]
    [InlineData("A/B 100% #1?")]
    public void AnItemNameSurvivesTheLink(string name)
    {
        var page = NotificationRoute.For(new Dictionary<string, string> { ["action"] = "viewItem", ["item"] = name })!;

        // The same way App.HandleProtocolActivation reads it.
        var segment = Assert.Single(page.AbsolutePath.Trim('/').Split('/'));
        Assert.Equal(name, Uri.UnescapeDataString(segment));
        Assert.Empty(page.Query);
    }

    [Theory]
    [InlineData("dismiss")]
    [InlineData("restartLater")]
    public void DismissingOpensNothing(string action) =>
        Assert.Null(NotificationRoute.For(new Dictionary<string, string> { ["action"] = action }));
}
