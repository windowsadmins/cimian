using Xunit;
using Cimian.CLI.managedsoftwareupdate.Models;
using Cimian.CLI.managedsoftwareupdate.Services;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>
/// The end-of-run script, which check-only runs call too: it is skipped only on request, and nothing
/// it does can fail the run.
/// </summary>
public class PostflightAfterRunTests
{
    private static UpdateEngine Engine(Func<Task<(bool, string)>> script, CimianConfig? config = null)
    {
        var engine = new UpdateEngine(config ?? new CimianConfig());
        engine.PostflightRunner = _ => script();
        return engine;
    }

    [Fact]
    public async Task RunsTheScriptOnce()
    {
        var calls = 0;
        var engine = Engine(() => { calls++; return Task.FromResult((true, "")); });

        await engine.RunPostflightAfterReportsAsync(skipPostflight: false, CancellationToken.None);

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IsSkippedByTheFlagOrTheSetting(bool flag, bool setting)
    {
        var calls = 0;
        var engine = Engine(() => { calls++; return Task.FromResult((true, "")); },
            new CimianConfig { NoPostflight = setting });

        await engine.RunPostflightAfterReportsAsync(flag, CancellationToken.None);

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AFailingScriptDoesNotFailTheRun()
    {
        var engine = Engine(() => Task.FromResult((false, "Script execution timed out")));

        await engine.RunPostflightAfterReportsAsync(skipPostflight: false, CancellationToken.None);
    }

    [Fact]
    public async Task AScriptThatThrowsDoesNotFailTheRun()
    {
        var engine = Engine(() => throw new InvalidOperationException("cannot start"));

        await engine.RunPostflightAfterReportsAsync(skipPostflight: false, CancellationToken.None);
    }
}
