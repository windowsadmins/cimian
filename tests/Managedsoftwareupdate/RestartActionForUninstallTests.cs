using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.Core.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// restart_action_for_uninstall, ported from Munki 7.4's RestartActionForUninstall
/// (installer.swift requiresRestartForUninstall): a removal uses it when present
/// and falls back to restart_action; an install always uses restart_action.
/// </summary>
public class RestartActionForUninstallTests
{
    [Fact]
    public void Binds_FromCatalogYaml()
    {
        const string yaml = """
            name: Driver
            version: 1.0
            restart_action: RequireRestart
            restart_action_for_uninstall: RequireLogout
            """;

        var item = YamlUtils.Deserializer.Deserialize<CatalogItem>(yaml)!;

        Assert.Equal("RequireRestart", item.RestartAction);
        Assert.Equal("RequireLogout", item.RestartActionForUninstall);
    }

    [Theory]
    [InlineData("RequireRestart", "RequireLogout", false, "RequireRestart")]
    [InlineData("RequireRestart", "RequireLogout", true, "RequireLogout")]
    [InlineData("RequireRestart", null, true, "RequireRestart")]
    [InlineData(null, "RecommendRestart", true, "RecommendRestart")]
    [InlineData(null, "RecommendRestart", false, null)]
    [InlineData("RequireRestart", "None", true, "None")]
    public void EffectiveRestartAction_PrefersUninstallKeyOnlyForRemoval(
        string? restartAction, string? forUninstall, bool removal, string? expected)
    {
        var item = new CatalogItem { Name = "x", RestartAction = restartAction, RestartActionForUninstall = forUninstall };

        Assert.Equal(expected, item.EffectiveRestartAction(removal));
    }
}
