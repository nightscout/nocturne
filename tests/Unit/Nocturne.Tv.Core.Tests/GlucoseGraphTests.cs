using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

public class GlucoseGraphTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static GlucoseGraph Graph(double? low, double? high, bool mmol, params (double HoursAgo, double Mgdl)[] points) =>
        GlucoseGraph.Of(new GlucoseHistory([.. points.Select(p => new GlucosePoint(Now.AddHours(-p.HoursAgo), p.Mgdl))], low is null ? null : new GlucoseLimits(54, low.Value, high!.Value, 250), mmol), Now, Theme.Nocturne);

    [Fact]
    public void A_dot_is_placed_by_its_time_and_value_and_what_is_older_than_the_graph_is_left_out()
    {
        var graph = Graph(70, 180, false, (7, 100), (6, 36), (3, 153), (0, 270), (-0.1, 270));

        graph.Dots.Select(d => (d.X, d.Y)).Should().Equal((0, 1), (0.5, 0.5), (1, 0), (1, 0));
    }

    [Fact]
    public void A_dot_has_the_color_of_its_glucose_and_none_of_them_where_the_limits_are_not_known()
    {
        Graph(70, 180, false, (1, 90)).Dots.Single().Color.Should().Be(Theme.Nocturne.Of(90, new GlucoseLimits(54, 70, 180, 250)).Rgb);

        var graph = Graph(null, null, false, (1, 90));
        (graph.Low, graph.High, graph.Dots.Single().Color).Should().Be((null, null, Theme.Nocturne.Muted.Rgb));
    }

    [Theory]
    [InlineData(5, 15, false)]
    [InlineData(5, 15.5, true)]
    [InlineData(1, 3.5, true)]
    [InlineData(15, 44, false)]
    [InlineData(15, 46, true)]
    public void The_line_breaks_where_more_than_three_times_the_usual_time_passed(double usual, double before, bool breaks)
    {
        var minutes = Enumerable.Range(0, 5).Select(i => before + (i * usual)).Concat(Enumerable.Range(0, 5).Select(i => -i * usual));

        var gaps = Graph(70, 180, false, [.. minutes.Select(m => ((m + 100) / 60, 100.0)).OrderByDescending(p => p.Item1)]).Dots.Select(d => d.AfterGap);

        gaps.Should().Equal(Enumerable.Range(0, 10).Select(i => i == 5 && breaks));
    }

    [Fact]
    public void Two_measurements_far_apart_are_not_joined()
    {
        Graph(70, 180, false, (5, 65), (0, 121)).Dots.Select(d => d.AfterGap).Should().Equal(false, true);
    }

    [Theory]
    [InlineData(true, "3.9", "10.0")]
    [InlineData(false, "70", "180")]
    public void The_limits_are_in_the_unit_of_the_person(bool mmol, string low, string high)
    {
        var graph = Graph(70, 180, mmol);

        (graph.Low!.Value.Label, graph.High!.Value.Label).Should().Be((low, high));
    }

    [Fact]
    public void A_glucose_above_the_usual_top_makes_room_for_itself_and_one_below_the_bottom_stays_on_it()
    {
        var graph = Graph(70, 180, false, (2, 20), (1, 400), (0, 270));

        graph.Dots[0].Y.Should().Be(1);
        graph.Dots[1].Y.Should().Be(0);
        graph.Dots[2].Y.Should().BeGreaterThan(0);
    }
}
