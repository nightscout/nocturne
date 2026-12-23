using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class StateSpanSuccessionRuleTests
{
    private const string PumpMode = nameof(StateSpanCategory.PumpMode);
    private const string Override = nameof(StateSpanCategory.Override);
    private const string Suspended = nameof(PumpModeState.Suspended);
    private const string Automatic = nameof(PumpModeState.Automatic);

    private static readonly DateTime Start = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = Start.AddHours(1);

    [Fact]
    public void ALaterSpanOfTheSameLine_EndsTheOpenOne()
    {
        StateSpanSuccessionRule.Follows(PumpMode, Suspended, Start, PumpMode, Suspended, Later, null)
            .Should().BeTrue();
        StateSpanSuccessionRule.Follows(PumpMode, Automatic, Start, PumpMode, nameof(PumpModeState.Manual), Later, Later.AddHours(1))
            .Should().BeTrue();
    }

    [Fact]
    public void ALaterSpanThatEndsAtItsOwnStart_DoesNotEndTheOpenOne_InPumpMode()
    {
        StateSpanSuccessionRule.Follows(PumpMode, Suspended, Start, PumpMode, Suspended, Later, Later)
            .Should().BeFalse();
        StateSpanSuccessionRule.EndsNothing(PumpMode, Later, Later).Should().BeTrue();
    }

    [Fact]
    public void ALaterSpanOfAnotherLine_DoesNotEndTheOpenOne_InPumpMode()
    {
        StateSpanSuccessionRule.Follows(PumpMode, Suspended, Start, PumpMode, Automatic, Later, null)
            .Should().BeFalse();
        StateSpanSuccessionRule.Follows(PumpMode, Automatic, Start, PumpMode, Suspended, Later, null)
            .Should().BeFalse();
    }

    [Fact]
    public void AnyLaterSpan_EndsTheOpenOne_InOverride_EvenOneThatEndsAtItsOwnStart()
    {
        StateSpanSuccessionRule.Follows(Override, "Pre-Meal", Start, Override, "Workout", Later, null)
            .Should().BeTrue();
        StateSpanSuccessionRule.Follows(Override, "Pre-Meal", Start, Override, "Pre-Meal", Later, Later)
            .Should().BeTrue();
        StateSpanSuccessionRule.EndsNothing(Override, Later, Later).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ASpanThatStartsNoLaterThanTheOpenOne_DoesNotEndIt(int minutesAfter)
    {
        StateSpanSuccessionRule.Follows(PumpMode, Suspended, Start, PumpMode, Suspended, Start.AddMinutes(minutesAfter), null)
            .Should().BeFalse();
    }

    [Fact]
    public void ASpanOfAnotherCategory_DoesNotEndTheOpenOne()
    {
        StateSpanSuccessionRule.Follows(PumpMode, Suspended, Start, Override, Suspended, Later, null)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("Running", true)]
    [InlineData("running", true)]
    [InlineData("Suspended", false)]
    [InlineData(null, false)]
    public void AnOpenLoopSuspension_EndsOnlyAtARunningLoop(string? later, bool ends)
    {
        StateSpanSuccessionRule.Follows("LoopSuspension", Suspended, Start, "LoopSuspension", later, Later, Later)
            .Should().Be(ends);
    }

    [Theory]
    [InlineData("PumpMode", true)]
    [InlineData("pumpmode", true)]
    [InlineData("Override", false)]
    [InlineData("TemporaryTarget", false)]
    [InlineData("Motion", false)]
    [InlineData("LoopSuspension", false)]
    public void OnlyPumpModeIsLineScoped(string category, bool expected)
    {
        StateSpanSuccessionRule.LineScoped(category).Should().Be(expected);
    }
}
