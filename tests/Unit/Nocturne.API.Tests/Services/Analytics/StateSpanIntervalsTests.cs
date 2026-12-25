using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class StateSpanIntervalsTests
{
    private static StateSpan Span(long start, long? end, StateSpanCategory category = StateSpanCategory.Illness) => new()
    {
        Category = category,
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
    };

    [Fact]
    public void ASpanIsItsStartAndEnd_AndAnOpenOneEndsWhereTheCallerSays()
    {
        var spans = new Dictionary<StateSpanCategory, List<StateSpan>>
        {
            [StateSpanCategory.Illness] = [Span(1_000, 2_000), Span(3_000, null)],
        };

        StateSpanIntervals.Of(spans, StateSpanCategory.Illness, 9_000).Select(s => s.Interval)
            .Should().Equal(new MillsInterval(1_000, 2_000), new MillsInterval(3_000, 9_000));
    }

    [Fact]
    public void ACategoryNoSpanWasReadFor_HasNoIntervals_AndOtherCategoriesAreLeftOut()
    {
        var spans = new Dictionary<StateSpanCategory, List<StateSpan>>
        {
            [StateSpanCategory.Override] = [Span(1_000, 2_000)],
        };

        StateSpanIntervals.Of(spans, StateSpanCategory.Illness, 9_000).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, 24)]
    [InlineData(StateSpanCategory.Illness, 72)]
    [InlineData(StateSpanCategory.Override, 72)]
    public void AnOpenSpanOfThreeDays_EndsAtItsLongestRunOnlyWhereItsCategoryHasOne(StateSpanCategory category, int endHours)
    {
        const long hour = 3_600_000;
        var spans = new Dictionary<StateSpanCategory, List<StateSpan>> { [category] = [Span(0, null, category)] };

        StateSpanIntervals.Of(spans, category, 72 * hour).Should().ContainSingle()
            .Which.Interval.Should().Be(new MillsInterval(0, endHours * hour));
        StateSpanIntervals.Of(spans, category, 5 * hour).Should().ContainSingle()
            .Which.Interval.Should().Be(new MillsInterval(0, 5 * hour));
    }

    [Fact]
    public void AnExerciseWithALaterStoredEnd_KeepsIt()
    {
        const long hour = 3_600_000;
        var spans = new Dictionary<StateSpanCategory, List<StateSpan>>
        {
            [StateSpanCategory.Exercise] = [Span(0, 30 * hour, StateSpanCategory.Exercise)],
        };

        StateSpanIntervals.Of(spans, StateSpanCategory.Exercise, 72 * hour).Single().Interval
            .Should().Be(new MillsInterval(0, 30 * hour));
    }
}
