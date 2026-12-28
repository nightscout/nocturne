using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class StateSpanLongestRunTests
{
    [Fact]
    public void OnlyAnExerciseAndAPumpConnectionProblemHaveALongestRun()
    {
        Enum.GetValues<StateSpanCategory>()
            .Where(category => StateSpanLongestRun.Of(category) is not null)
            .Should().BeEquivalentTo([StateSpanCategory.Exercise, StateSpanCategory.PumpConnectivity]);
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise)]
    [InlineData(StateSpanCategory.PumpConnectivity)]
    public void TheLongestRunIsADay(StateSpanCategory category) =>
        StateSpanLongestRun.Of(category).Should().Be(TimeSpan.FromHours(24));

    private static readonly DateTime Start = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    private static StateSpan Span(StateSpanCategory category, DateTime? end = null) =>
        new() { Category = category, StartTimestamp = Start, EndTimestamp = end };

    [Theory]
    [InlineData(StateSpanCategory.Exercise)]
    [InlineData(StateSpanCategory.PumpConnectivity)]
    public void ASpanWithNoEndAndALongestRun_EndsADayAfterItsStart_OnceThatIsPast(StateSpanCategory category)
    {
        var limit = Start.AddHours(24).ToMills();
        var span = Span(category);

        span.LatestEndMills.Should().Be(limit);
        span.EndMillsAt(limit - 1).Should().BeNull("it can still run");
        span.EndMillsAt(limit).Should().Be(limit);
        span.EndMillsAt(limit + 1).Should().Be(limit);
        span.EndMills.Should().BeNull("the stored end stays unknown");
    }

    [Theory]
    [InlineData(StateSpanCategory.Illness)]
    [InlineData(StateSpanCategory.Travel)]
    [InlineData(StateSpanCategory.Override)]
    public void ASpanSomethingEnds_RunsForWeeks(StateSpanCategory category)
    {
        var span = Span(category);

        span.LatestEndMills.Should().BeNull();
        span.EndMillsAt(Start.AddDays(21).ToMills()).Should().BeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(72)]
    public void AStoredEnd_IsTheEndHoweverLate(int hours)
    {
        var end = Start.AddHours(hours);
        var span = Span(StateSpanCategory.Exercise, end);

        span.LatestEndMills.Should().Be(end.ToMills());
        span.EndMillsAt(Start.ToMills()).Should().Be(end.ToMills());
    }
}
