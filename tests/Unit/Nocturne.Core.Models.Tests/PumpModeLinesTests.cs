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

    [Theory]
    [InlineData("Suspended", PumpModeState.Suspended)]
    [InlineData("suspended", PumpModeState.Suspended)]
    [InlineData("SUSPENDED", PumpModeState.Suspended)]
    [InlineData("Automatic", PumpModeState.Automatic)]
    [InlineData("easeoff", PumpModeState.EaseOff)]
    [InlineData("OFF", PumpModeState.Off)]
    [InlineData("0", null)]
    [InlineData("8", null)]
    [InlineData(" Suspended", null)]
    [InlineData("Manual ", null)]
    [InlineData("Automatic,Manual", null)]
    [InlineData("Turbo", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ModeOf_ReadsAMembersNameInAnyCase_AndNothingElse(string? state, PumpModeState? expected)
    {
        PumpModeLines.ModeOf(state).Should().Be(expected);
    }

    /// <summary>A state is the Suspended mode exactly when it is on the suspension line.</summary>
    [Fact]
    public void ModeOf_IsSuspendedExactlyForTheStatesOnTheSuspensionLine()
    {
        string?[] states = [.. Enum.GetNames<PumpModeState>(), "suspended", "SuSpEnDeD", " Suspended", "8", "", null];

        states.Should().OnlyContain(s =>
            (PumpModeLines.ModeOf(s) == PumpModeState.Suspended) == (PumpModeLines.Of(s) == PumpModeLine.Suspension));
    }
}
