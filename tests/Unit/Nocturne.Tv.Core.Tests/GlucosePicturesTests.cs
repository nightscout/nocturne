using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

public class GlucosePicturesTests
{
    private static readonly Theme Colors = Theme.Nocturne;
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
    public void The_pieces_of_a_line_go_on_around_its_corners()
    {
        var picture = new Picture(12, 12, Black);

        picture.Dashes([new Place(0, 1.5), new Place(5, 1.5), new Place(5, 1.5), new Place(9, 1.5)], 3, 3, 1, new Ink(White));
        picture.Dashes([new Place(4, 6.5)], 3, 3, 1, new Ink(White));

        string.Concat(Enumerable.Range(0, 12).Select(x => picture.At(x, 1) == White ? '#' : '.')).Should().Be("###...###...");
        Enumerable.Range(0, 12).Select(x => picture.At(x, 6)).Should().OnlyContain(c => c == Black);
    }

    [Fact]
    public async Task A_line_in_pieces_ends_however_uneven_its_places_are()
    {
        // A forecast of an hour on the scale of the TV: with these the rest of a piece can be too small to add to where it is.
        var random = new Random(1);
        var drawing = Task.Run(() =>
        {
            var picture = new Picture(1, 1, Black);
            for (var line = 0; line < 2_000; line++)
            {
                var mgdl = 150;
                Place[] places =
                [
                    .. Enumerable.Range(0, 13).Select(i => new Place(
                        144 + (910 * (6 + (i / 12.0)) / 7), 250 + (540 * (1 - ((mgdl += random.Next(-12, 13)) / 300.0))))),
                ];
                picture.Dashes(places, 12, 6, 1, new Ink(White));
                picture.Dashes(places, 8, 4, 1, new Ink(White));
            }
        });

        await drawing.WaitAsync(TimeSpan.FromSeconds(20));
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

    [Fact]
    public void The_color_of_the_field_runs_along_into_the_newest_glucose()
    {
        var picture = Draw(GlucoseField.InRange);
        var field = Colors.Field(GlucoseField.InRange).Rgb;

        picture.At(299, 100).Should().Be(field);
        picture.At(150, 100).Should().Be(Colors.Newest(GlucoseField.InRange).Rgb);
        picture.At(220, 100).Should().NotBe(Colors.Page.Rgb);
        picture.At(220, 110).Should().Be(Colors.Page.Rgb, "the line is thin there");
        picture.At(299, 120).Should().Be(field, "it is wide where it leaves the field");
    }

    [Fact]
    public void The_line_to_a_glucose_lower_than_the_field_leaves_it_at_its_end_and_turns_down()
    {
        var picture = Draw(GlucoseField.InRange, fieldBottom: 60);

        picture.At(220, 100).Should().Be(Colors.Page.Rgb);
        picture.At(220, 58).Should().NotBe(Colors.Page.Rgb);
        picture.At(150, 75).Should().Be(Colors.Newest(GlucoseField.InRange).Rgb);
        picture.At(299, 62).Should().Be(Colors.Page.Rgb);
    }

    [Fact]
    public void An_old_glucose_is_an_open_circle_and_nothing_is_known_after_it()
    {
        var picture = Draw(GlucoseField.Old);

        picture.At(150, 100).Should().Be(Colors.Page.Rgb);
        picture.At(155, 100).Should().Be(Colors.OnField(GlucoseField.Old).Rgb);
        Columns(picture).Should().Contain(x => x > 200).And.NotContain(x => x < 140);
    }

    [Fact]
    public void Without_any_glucose_nothing_is_known_of_the_whole_time()
    {
        var picture = GlucosePictures.Graph(null, GlucoseField.None, 300, 200, new Plot(20, 0, 280, 200), new FieldSide(300, 0, 200), scale: 1, Colors);

        Columns(picture).Should().Contain(x => x < 40).And.Contain(x => x > 260);
    }

    [Fact]
    public void Each_icon_has_its_own_picture()
    {
        var icons = Enum.GetValues<Icon>().Select(i => IconPictures.Draw(i, 48, Colors.Text, Colors.Page).Pixels).ToList();

        icons.Add(new Picture(48, 48, Colors.Page.Rgb).Pixels);
        icons.Select(Convert.ToBase64String).Should().OnlyHaveUniqueItems();
    }

    /// <summary>The columns in which something is drawn near the top.</summary>
    private static List<int> Columns(Picture picture) =>
        [.. Enumerable.Range(0, picture.Width).Where(x => Enumerable.Range(0, 40).Any(y => picture.At(x, y) != Colors.Page.Rgb))];

    [Theory]
    [InlineData(1, 48)]
    [InlineData(3, 120)]
    public void A_fast_trend_has_more_arrows(int count, int width)
    {
        var picture = GlucosePictures.Arrow(new TrendArrow(0, count), 48, GlucoseField.Low, Colors);

        picture.Width.Should().Be(width);
        Enumerable.Range(0, count).Should().OnlyContain(i => OpacityAt(picture, 24 + (i * 36), 24) == 255);
        OpacityAt(picture, 2, 2).Should().Be(0);
        picture.At(24, 24).Should().Be(Colors.OnField(GlucoseField.Low).Rgb);
    }

    [Theory]
    [InlineData(0, 24, 6)]
    [InlineData(90, 42, 24)]
    [InlineData(180, 24, 42)]
    public void The_arrow_points_where_the_glucose_goes(int degrees, int x, int y)
    {
        OpacityAt(GlucosePictures.Arrow(new TrendArrow(degrees, 1), 48, GlucoseField.Low, Colors), x, y).Should().Be(255);
    }

    private static byte OpacityAt(Picture picture, int x, int y) => picture.Pixels[(((y * picture.Width) + x) * 4) + 3];

    private static Picture Draw(GlucoseField field, int fieldBottom = 200) =>
        GlucosePictures.Graph(
            new GlucoseGraph([new GraphDot(0.5, 0.5, White, AfterGap: false)], null, null), field, 300, 200, new Plot(0, 0, 300, 200),
            new FieldSide(300, 0, fieldBottom), scale: 1, Colors);
}
