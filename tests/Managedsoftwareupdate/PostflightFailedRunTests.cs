using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

[Collection(ConsoleOutputCollection.Name)]
public class PostflightFailedRunTests
{
    private static (UpdateEngine Engine, Func<int> Calls) Engine(CimianConfig? config = null)
    {
        var calls = 0;
        var engine = new UpdateEngine(config ?? new CimianConfig());
        engine.PostflightRunner = _ =>
        {
            calls++;
            return Task.FromResult((true, ""));
        };
        return (engine, () => calls);
    }

    [Fact]
    public async Task AFailedRunCallsPostflight()
    {
        var (engine, calls) = Engine();

        await engine.FinishFailedRunAsync(skipPostflight: false, CancellationToken.None);

        Assert.Equal(1, calls());
    }

    [Fact]
    public async Task AFailureAfterPostflightDoesNotCallItAgain()
    {
        var (engine, calls) = Engine();

        await engine.RunPostflightAfterReportsAsync(skipPostflight: false, CancellationToken.None);
        await engine.FinishFailedRunAsync(skipPostflight: false, CancellationToken.None);

        Assert.Equal(1, calls());
    }

    [Fact]
    public async Task SkippedAndCancelledRunsDoNotCallIt()
    {
        var (engine, calls) = Engine();

        await engine.FinishFailedRunAsync(skipPostflight: true, CancellationToken.None);
        await engine.FinishFailedRunAsync(skipPostflight: false, new CancellationToken(canceled: true));

        Assert.Equal(0, calls());
    }
}
