using Cimian.Core.Models;
using Cimian.Engine.Predicates;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cimian.Tests.Managedsoftwareupdate;

/// <summary>The serial_number fact in conditions, as in Munki.</summary>
public class SerialNumberFactTests
{
    private readonly PredicateEngine _engine = new(NullLogger<PredicateEngine>.Instance);

    [Theory]
    [InlineData("serial_number == \"abc1234\"", true)]
    [InlineData("serial_number IN [\"XYZ\", \"ABC1234\"]", true)]
    [InlineData("serial_number BEGINSWITH \"ABC\"", true)]
    [InlineData("serial_number == \"XYZ\"", false)]
    public async Task MatchesTheSerialNumber(string condition, bool expected)
    {
        var facts = new SystemFacts { SerialNumber = "ABC1234" };

        Assert.Equal(expected, await _engine.EvaluateConditionAsync(condition, facts));
    }

    [Fact]
    public async Task ACustomFactOfTheSameNameWins()
    {
        var facts = new SystemFacts { SerialNumber = "ABC1234" };
        facts.CustomFacts["serial_number"] = "FROM-SCRIPT";

        Assert.True(await _engine.EvaluateConditionAsync("serial_number == \"FROM-SCRIPT\"", facts));
    }
}
