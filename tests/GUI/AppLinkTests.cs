using Cimian.Core.Branding;
using Cimian.Core.Services;
using Xunit;

namespace Cimian.Tests.GUI;

public class AppLinkTests
{
    [Theory]
    [InlineData("cimian://software", AppLinkPage.Software, null)]
    [InlineData("cimian://categories", AppLinkPage.Categories, null)]
    [InlineData("cimian://myitems", AppLinkPage.MyItems, null)]
    [InlineData("cimian://updates", AppLinkPage.Updates, null)]
    [InlineData("cimian://updates/", AppLinkPage.Updates, null)]
    [InlineData("CIMIAN://History", AppLinkPage.History, null)]
    [InlineData("cimian://", AppLinkPage.Software, null)]
    [InlineData("cimian://item/Firefox", AppLinkPage.Item, "Firefox")]
    [InlineData("cimian://item/Google%20Chrome", AppLinkPage.Item, "Google Chrome")]
    [InlineData("cimian://showitem?name=Firefox", AppLinkPage.Item, "Firefox")]
    [InlineData("cimian://item", AppLinkPage.Software, null)]
    [InlineData("cimian://updatedetail/Firefox", AppLinkPage.UpdateDetail, "Firefox")]
    [InlineData("cimian://category/Audio%2FVideo", AppLinkPage.Category, "Audio/Video")]
    [InlineData("cimian://detail-Firefox", AppLinkPage.Item, "Firefox")]
    [InlineData("cimian://detail-Firefox.html", AppLinkPage.Item, "Firefox")]
    [InlineData("cimian://updatedetail-Firefox", AppLinkPage.UpdateDetail, "Firefox")]
    [InlineData("cimian://category-Productivity", AppLinkPage.Category, "Productivity")]
    [InlineData("cimian://category-all", AppLinkPage.Software, null)]
    [InlineData("cimian://developer-Example", AppLinkPage.Software, null)]
    [InlineData("cimian://notify", AppLinkPage.Updates, null)]
    public void Parse_ReadsAPage(string link, AppLinkPage page, string? name)
    {
        Assert.Equal(new AppLink(page, name), AppLink.Parse(link));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/")]
    [InlineData("file:///C:/Windows")]
    [InlineData("cimian://install/Firefox")]
    [InlineData("cimian://remove/Firefox")]
    [InlineData("cimian://restartNow")]
    [InlineData("cimian://logoutNow")]
    [InlineData("cimian://run?cmd=calc")]
    [InlineData("cimian://item/..")]
    [InlineData("cimian://item/..%5C..%5Cx")]
    [InlineData("cimian://item/%2Fetc%2Fpasswd")]
    [InlineData("cimian://item/a/b")]
    [InlineData("cimian://item/a%0Ab")]
    [InlineData("cimian://updates/extra")]
    public void Parse_RefusesAnythingElse(string? link)
    {
        Assert.Null(AppLink.Parse(link));
    }

    [Fact]
    public void Parse_RefusesAnOverlongLink()
    {
        Assert.Null(AppLink.Parse("cimian://item/" + new string('a', 201)));
        Assert.Null(AppLink.Parse("cimian://updates?x=" + new string('a', 2000)));
    }

    [Fact]
    public void FromArguments_TakesExactlyOneArgument()
    {
        Assert.Equal(new AppLink(AppLinkPage.Updates), AppLink.FromArguments(["cimian://updates"]));
        Assert.Null(AppLink.FromArguments([]));
        Assert.Null(AppLink.FromArguments(["cimian://item/x", "--extra"]));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\Cimian\\Managed Software Center.exe\" \"cimian://item/Firefox\"")]
    [InlineData("\"cimian://item/Firefox\"")]
    public void ArgumentsOf_DropsOnlyTheProgramPath(string commandLine)
    {
        Assert.Equal(["cimian://item/Firefox"], AppLink.ArgumentsOf(commandLine));
    }

    [Theory]
    [InlineData("munki://detail-Google%20Chrome.html", AppLinkPage.Item, "Google Chrome")]
    [InlineData("cimian://category/Browsers", AppLinkPage.Category, "Browsers")]
    public void BannerLinks_ParseToTheSamePage(string href, AppLinkPage page, string name)
    {
        var link = BrandingLink.Parse(href)!;

        Assert.Equal(new AppLink(page, name), AppLink.Parse(link.Uri.OriginalString));
    }
}
