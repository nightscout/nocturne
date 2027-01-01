using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class GlucoseRowsTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid[] Ids = [.. Enumerable.Range(0, 4).Select(_ => Guid.NewGuid())];

    private readonly GlucoseRows _rows = new();

    private int[] Heights(int minutes, params GlucoseField[] fields) =>
        [.. _rows.Of([.. fields.Select((f, i) => (Ids[i], f))], GlucoseRows.Top, Start.AddMinutes(minutes)).Select(r => r.Height)];

    [Theory]
    [InlineData(1, GlucoseRows.Top)]
    [InlineData(2, GlucoseRows.Top)]
    [InlineData(3, GlucoseRows.Top)]
    [InlineData(4, GlucoseRows.Top)]
    [InlineData(2, 112)]
    [InlineData(3, 112)]
    [InlineData(4, 112)]
    public void The_rows_are_under_each_other_and_above_the_hours(int people, int top)
    {
        foreach (var first in new[] { GlucoseField.InRange, GlucoseField.Low })
        {
            var rows = new GlucoseRows().Of([.. Ids.Take(people).Select((id, i) => (id, i == 0 ? first : GlucoseField.InRange))], top, Start);

            rows[0].Top.Should().Be(top);
            rows.Zip(rows.Skip(1), (a, b) => b.Top - a.Top - a.Height).Should().OnlyContain(gap => gap == 16);
            rows.Should().OnlyContain(r => r.Top + r.Height <= 1008 && r.Height >= 180);
        }
    }

    [Theory]
    [InlineData(GlucoseField.VeryLow, GlucoseField.Low, GlucoseField.VeryHigh, 0)]
    [InlineData(GlucoseField.VeryHigh, GlucoseField.InRange, GlucoseField.Low, 2)]
    [InlineData(GlucoseField.High, GlucoseField.VeryHigh, GlucoseField.Old, 1)]
    [InlineData(GlucoseField.Low, GlucoseField.Low, GlucoseField.VeryHigh, null)]
    [InlineData(GlucoseField.High, GlucoseField.Old, GlucoseField.None, null)]
    public void The_one_who_needs_help_first_has_the_higher_row(GlucoseField a, GlucoseField b, GlucoseField c, int? high)
    {
        int[] expected = [.. Enumerable.Range(0, 3).Select(i => high is null ? 317 : i == high ? 408 : 272)];

        Heights(0, a, b, c).Should().Equal(expected);
    }

    [Fact]
    public void Two_people_have_equal_rows() => Heights(0, GlucoseField.VeryLow, GlucoseField.InRange).Should().Equal(484, 484);

    [Fact]
    public void A_row_stays_high_until_the_glucose_was_back_for_a_while()
    {
        const GlucoseField Good = GlucoseField.InRange;
        int[] first = [408, 272, 272];
        Heights(0, GlucoseField.Low, Good, Good).Should().Equal(first);

        Heights(5, Good, Good, Good).Should().Equal(first);
        Heights(8, GlucoseField.Low, Good, Good).Should().Equal(first);
        Heights(17, Good, Good, Good).Should().Equal(first);
        Heights(18, Good, Good, Good).Should().Equal(317, 317, 317);
    }

    [Fact]
    public void A_row_gives_way_at_once_to_someone_who_needs_help_now()
    {
        Heights(0, GlucoseField.Low, GlucoseField.InRange, GlucoseField.InRange);

        Heights(1, GlucoseField.InRange, GlucoseField.InRange, GlucoseField.VeryHigh).Should().Equal(272, 272, 408);
    }
}
