using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class PumpModeLinesTests
{
    [Theory]
    [InlineData("Automatic", "Manual", true)]
    [InlineData("Manual", "Automatic", true)]
    [InlineData("Automatic", "Automatic", true)]
    [InlineData("Automatic", "Limited", true)]
    [InlineData("Boost", "EaseOff", true)]
    [InlineData("Sleep", "Off", true)]
    [InlineData("Suspended", "Suspended", true)]
    [InlineData("Automatic", "Suspended", false)]
    [InlineData("Suspended", "Manual", false)]
    [InlineData("Suspended", "Off", false)]
    [InlineData(null, "Automatic", true)]
    [InlineData(null, null, true)]
    [InlineData(null, "Suspended", false)]
    [InlineData("", "Manual", true)]
    [InlineData("Unknown", "Automatic", true)]
    [InlineData("Unknown", "Suspended", false)]
    [InlineData("suspended", "Suspended", true)]
    [InlineData("SUSPENDED", "Suspended", true)]
    [InlineData("sUsPeNdEd", "Automatic", false)]
    [InlineData("8", "Suspended", false)]
    public void OnOneLine_SuspendedInAnyCaseIsALineAlone_AndEveryOtherStateIsOnTheLoopLine(string? state, string? other, bool expected)
    {
        PumpModeLines.OnOneLine(state, other).Should().Be(expected);
    }

    /// <summary>A query reads the same line a span's state is on.</summary>
    [Fact]
    public void On_MatchesExactlyTheStatesOfTheLine()
    {
        string[] otherCases = ["suspended", "SUSPENDED", "sUsPeNdEd"];
        string?[] states = [.. Enum.GetNames<PumpModeState>(), null, "", "Unknown", "suspended ", .. otherCases];
        string[] suspended = [nameof(PumpModeState.Suspended), .. otherCases];
        var onLoop = PumpModeLines.On(PumpModeLine.Loop).Compile();
        var onSuspension = PumpModeLines.On(PumpModeLine.Suspension).Compile();

        states.Where(s => onSuspension(s)).Should().Equal(suspended);
        states.Where(s => onLoop(s)).Should().Equal(states.Where(s => !suspended.Contains(s)));
        states.Should().OnlyContain(s => onLoop(s) == (PumpModeLines.Of(s) == PumpModeLine.Loop));
    }
}
