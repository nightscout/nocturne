using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class StateSpanIntervalsTests
{
    private static StateSpan Span(long start, long? end) => new()
    {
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
}
