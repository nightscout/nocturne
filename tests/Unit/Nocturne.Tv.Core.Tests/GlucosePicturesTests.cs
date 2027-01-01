using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

public class GlucosePicturesTests
{
    private static readonly Rgb White = new(255, 255, 255);
    private static readonly Rgb Black = new(0, 0, 0);

    [Fact]
    public void A_shape_fills_what_it_covers_and_half_of_a_pixel_gets_half_its_color()
    {
        var picture = new Picture(6, 4, Black);

        picture.Fill([new Place(1, 1), new Place(3.5, 1), new Place(3.5, 3), new Place(1, 3)], _ => White);

        Enumerable.Range(0, 6).Select(x => picture.At(x, 1).R).Should().Equal(0, 255, 255, 128, 0, 0);
        picture.At(1, 0).Should().Be(Black);
        picture.At(1, 3).Should().Be(Black);
    }

    [Fact]
    public void A_shape_that_reaches_outside_is_cut_at_the_edges()
    {
        var picture = new Picture(4, 4, Black);

        picture.Fill([new Place(-9, -9), new Place(20, -9), new Place(20, 20), new Place(-9, 20)], _ => White);
        picture.Disc(new Place(-20, 2), 3, Black);
        picture.Line(new Place(2, 2), new Place(2, 2), 3, Black);

        picture.Pixels.Should().OnlyContain(b => b == 255);
    }

    [Theory]
    [InlineData(30, 0xDE, 0x21, 0x31)]
    [InlineData(40, 0xDE, 0x21, 0x31)]
    [InlineData(400, 0xBF, 0x2E, 0xA9)]
    public void The_ends_of_the_scale_keep_their_color(double mgdl, byte r, byte g, byte b)
    {
        var color = GlucoseColors.Of(mgdl);

        new[] { color.R - r, color.G - g, color.B - b }.Should().OnlyContain(off => Math.Abs(off) <= 12);
    }

    [Fact]
    public void The_color_of_the_field_runs_down_into_the_newest_glucose()
    {
        var picture = Draw(GlucoseField.InRange);

        picture.At(150, 0).Should().Be(GlucoseColors.Field(GlucoseField.InRange));
        picture.At(150, 100).Should().Be(GlucoseColors.Newest(GlucoseField.InRange));
        picture.At(150, 50).Should().NotBe(GlucoseColors.Page);
        picture.At(140, 50).Should().Be(GlucoseColors.Page, "the line is thin there");
        picture.At(130, 0).Should().Be(GlucoseColors.Field(GlucoseField.InRange), "it is wide where it leaves the field");
    }

    [Fact]
    public void An_old_glucose_is_an_open_circle()
    {
        var picture = Draw(GlucoseField.Old);

        picture.At(150, 100).Should().Be(GlucoseColors.Page);
        picture.At(155, 100).Should().Be(GlucoseColors.Old);
    }

    [Theory]
    [InlineData(1, 48)]
    [InlineData(3, 120)]
    public void A_fast_trend_has_more_arrows(int count, int width)
    {
        var picture = GlucosePictures.Arrow(new TrendArrow(0, count), 48, GlucoseField.Low, White);

        picture.Width.Should().Be(width);
        Enumerable.Range(0, count).Should().OnlyContain(i => picture.At(24 + (i * 36), 24) == White);
        picture.At(2, 2).Should().Be(GlucoseColors.Field(GlucoseField.Low));
    }

    [Theory]
    [InlineData(0, 24, 6)]
    [InlineData(90, 42, 24)]
    [InlineData(180, 24, 42)]
    public void The_arrow_points_where_the_glucose_goes(int degrees, int x, int y)
    {
        GlucosePictures.Arrow(new TrendArrow(degrees, 1), 48, GlucoseField.Low, White).At(x, y).Should().Be(White);
    }

    private static Picture Draw(GlucoseField field) =>
        GlucosePictures.Graph(
            new GlucoseGraph([new GraphDot(0.5, 0.5, White, AfterGap: false)], null, null), field, 300, 200, new Plot(0, 0, 300, 200), scale: 1);
}
