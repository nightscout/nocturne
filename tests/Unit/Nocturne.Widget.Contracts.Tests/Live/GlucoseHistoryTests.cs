using FluentAssertions;
using Nocturne.Core.Models.Widget;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class GlucoseHistoryTests
{
    private const long Minute = 60_000;
    private const long Now = 1_000 * Minute;

    [Fact]
    public void A_summary_that_is_not_full_replaces_everything_shown()
    {
        var shown = Readings(from: 0, to: 60, every: 5, sgv: 100);
        var summary = Summary(Readings(from: 0, to: 40, every: 5, sgv: 110));

        var merged = GlucoseHistory.Merge(shown, summary, hours: 1);

        merged.Should().HaveCount(9).And.OnlyContain(r => r.Sgv == 110);
        merged.Should().BeInAscendingOrder(r => r.Mills);
    }

    [Fact]
    public void A_full_summary_of_a_one_minute_sensor_keeps_the_older_readings_of_the_window()
    {
        var shown = Readings(from: 1, to: 90, every: 1, sgv: 100);
        var summary = Summary(Readings(from: 0, to: 12, every: 1, sgv: 110));

        var merged = GlucoseHistory.Merge(shown, summary, hours: 1);

        merged.Where(r => r.Sgv == 110).Should().HaveCount(13);
        merged.Where(r => r.Sgv == 100).Select(r => (Now - r.Mills) / Minute).Should().Equal(Enumerable.Range(13, 48).Reverse().Select(m => (long)m));
        merged.Should().BeInAscendingOrder(r => r.Mills);
    }

    [Fact]
    public void A_summary_with_every_reading_of_a_one_minute_sensor_replaces_everything_shown()
    {
        var shown = Readings(from: 1, to: 60, every: 1, sgv: 100);
        var summary = Summary(Readings(from: 0, to: 40, every: 1, sgv: 110));

        var merged = GlucoseHistory.Merge(shown, summary, hours: 1);

        merged.Should().HaveCount(41).And.OnlyContain(r => r.Sgv == 110);
    }

    [Fact]
    public void A_reading_deleted_or_corrected_inside_a_full_summary_is_replaced()
    {
        var shown = Readings(from: 0, to: 20, every: 1, sgv: 100);
        var sent = Readings(from: 0, to: 13, every: 1, sgv: 100).Where(r => r.Mills != Now - (5 * Minute)).ToList();
        sent.Single(r => r.Mills == Now - (3 * Minute)).Sgv = 70;

        var merged = GlucoseHistory.Merge(shown, Summary(sent), hours: 1);

        merged.Should().NotContain(r => r.Mills == Now - (5 * Minute));
        merged.Single(r => r.Mills == Now - (3 * Minute)).Sgv.Should().Be(70);
        merged.Should().HaveCount(20);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reading_without_a_value_is_not_drawn_and_does_not_hide_that_the_answer_was_cut(bool currentToo)
    {
        var shown = Readings(from: 13, to: 40, every: 1, sgv: 100);
        var summary = Summary(Readings(from: 0, to: 12, every: 1, sgv: 110));
        summary.History[3].Sgv = 0;
        if (currentToo)
            summary.Current = null;

        var merged = GlucoseHistory.Merge(shown, summary, hours: 1);

        merged.Should().OnlyContain(r => r.Sgv > 0);
        merged.Should().Contain(r => r.Mills == Now - (40 * Minute));
    }

    [Fact]
    public void A_summary_with_no_readings_clears_the_chart()
    {
        var shown = Readings(from: 0, to: 60, every: 5, sgv: 100);

        GlucoseHistory.Merge(shown, new V4SummaryResponse { ServerMills = Now }, hours: 1).Should().BeEmpty();
    }

    [Fact]
    public void The_current_reading_is_drawn_once()
    {
        var current = new V4GlucoseReading { Sgv = 110, Mills = Now };
        var summary = new V4SummaryResponse
        {
            ServerMills = Now,
            Current = current,
            History = [new V4GlucoseReading { Sgv = 110, Mills = Now }],
        };

        GlucoseHistory.Merge([], summary, hours: 1).Should().ContainSingle();
    }

    /// <summary>Readings from <paramref name="to"/> minutes ago up to <paramref name="from"/> minutes ago.</summary>
    private static List<V4GlucoseReading> Readings(int from, int to, int every, double sgv) =>
        Enumerable.Range(0, ((to - from) / every) + 1)
            .Select(i => new V4GlucoseReading { Sgv = sgv, Mills = Now - ((to - (i * every)) * Minute) })
            .ToList();

    private static V4SummaryResponse Summary(List<V4GlucoseReading> readings) => new()
    {
        ServerMills = Now,
        Current = readings[^1],
        History = readings[..^1],
    };
}
