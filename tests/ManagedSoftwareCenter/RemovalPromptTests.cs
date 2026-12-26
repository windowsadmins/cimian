using Cimian.GUI.ManagedSoftwareCenter.Services;
using Xunit;

namespace Cimian.Tests.ManagedSoftwareCenter;

public class RemovalPromptTests
{
    private readonly List<(string Title, string Message, string Ok, string Cancel)> _asked = new();
    private readonly List<(string Title, string Message)> _told = new();
    private bool _answer = true;

    private Task<bool> Ask(IReadOnlyList<string>? also, bool blocked = false, IReadOnlyList<string>? neededBy = null) =>
        RemovalPrompt.ConfirmAsync("Example App", also, blocked, neededBy,
            (title, message, ok, cancel) => { _asked.Add((title, message, ok, cancel)); return Task.FromResult(_answer); },
            (title, message) => { _told.Add((title, message)); return Task.CompletedTask; });

    [Fact]
    public async Task NothingElseGoes_NothingIsAsked()
    {
        Assert.True(await Ask(null));
        Assert.True(await Ask(Array.Empty<string>()));
        Assert.Empty(_asked);
        Assert.Empty(_told);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherItemsGo_TheyAreNamed_AndTheUserDecides(bool answer)
    {
        _answer = answer;

        Assert.Equal(answer, await Ask(new[] { "Example Plugin", "Example Addon" }));

        var asked = Assert.Single(_asked);
        Assert.Contains("Example App", asked.Title);
        Assert.Contains("Example Plugin", asked.Message);
        Assert.Contains("Example Addon", asked.Message);
        Assert.Equal("Remove", asked.Ok);
        Assert.Equal("Cancel", asked.Cancel);
    }

    [Fact]
    public async Task RefusedRemoval_NamesWhatNeedsIt_AndOffersNoRemoval()
    {
        Assert.False(await Ask(null, blocked: true, neededBy: new[] { "Example Suite" }));

        Assert.Empty(_asked);
        var told = Assert.Single(_told);
        Assert.Contains("Example App", told.Title);
        Assert.Contains("Example Suite", told.Message);
    }

    [Fact]
    public async Task RefusedRemoval_WithNothingToName_StillOffersNoRemoval()
    {
        Assert.False(await Ask(null, blocked: true));

        Assert.Empty(_asked);
        Assert.Single(_told);
    }
}
