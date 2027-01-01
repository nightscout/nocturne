using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>Where the graph is in its picture, in pixels.</summary>
public readonly record struct Plot(int Left, int Top, int Right, int Bottom)
{
    public double Across(double x) => Left + (x * (Right - Left));

    public double Down(double y) => Top + (y * (Bottom - Top));
}

/// <summary>Draws the graph and the arrow of the web app's glucose field.</summary>
public static class GlucosePictures
{
    /// <summary>With more dots than this they would touch, and the line says the same.</summary>
    private const int MostDots = 120;

    /// <summary>
    /// The graph under a field. The color of the field runs down from its lower edge, which is the top of the
    /// picture, into a line to the newest glucose. To an old one the line is dotted.
    /// </summary>
    /// <param name="graph">The graph.</param>
    /// <param name="field">The field above it.</param>
    /// <param name="width">How wide the picture is.</param>
    /// <param name="height">How high it is.</param>
    /// <param name="plot">Where the graph is in it.</param>
    /// <param name="scale">How many pixels of the TV stand for one of the web app.</param>
    /// <param name="theme">The colors.</param>
    public static Picture Graph(GlucoseGraph graph, GlucoseField field, int width, int height, Plot plot, double scale, Theme theme)
    {
        var picture = new Picture(width, height, theme.Page.Rgb);
        Add(picture, graph, field, plot, scale, theme);
        return picture;
    }

    /// <inheritdoc cref="Graph"/>
    /// <param name="drop">How wide the line to the newest glucose is where it leaves the field, in pixels of the web app.</param>
    internal static void Add(Picture picture, GlucoseGraph graph, GlucoseField field, Plot plot, double scale, Theme theme, double drop = 60)
    {
        AddLimit(picture, graph.Low, theme.Ranges.Low.Rgb, plot, scale);
        AddLimit(picture, graph.High, theme.Ranges.High.Rgb, plot, scale);
        if (graph.Dots.Count == 0)
            return;

        var places = graph.Dots.Select(d => new Place(plot.Across(d.X), plot.Down(d.Y))).ToList();
        var newest = places[places.Count - 1];
        var old = field is GlucoseField.Old or GlucoseField.None;
        // Of the time since an old one nothing is known.
        if (old)
            picture.Hatch(newest.X, plot.Top, plot.Right, plot.Bottom, 7 * scale, scale / 2, new Ink(theme.Muted.Rgb, 0.4));

        var dot = (graph.Dots.Count > MostDots ? 1.25 : 2.5) * scale;
        for (var i = 0; i < places.Count; i++)
        {
            if (i > 0 && !graph.Dots[i].AfterGap)
                picture.Line(places[i - 1], places[i], 2.5 * scale, graph.Dots[i].Color);
            picture.Disc(places[i], dot, graph.Dots[i].Color);
        }

        if (old)
            AddOld(picture, newest, scale, theme);
        else
            AddNewest(picture, newest, field, drop, scale, theme);
    }

    /// <summary>The arrow of a trend, or the two or three of them for a faster one.</summary>
    /// <param name="trend">The trend.</param>
    /// <param name="size">How high and wide one arrow is.</param>
    /// <param name="field">The field it is on.</param>
    /// <param name="theme">The colors.</param>
    public static Picture Arrow(TrendArrow trend, int size, GlucoseField field, Theme theme)
    {
        // The arrow of the web app, which is made on a square of 24 and has lines 4.25 wide.
        const double Half = 2.125;
        var aside = Half / Math.Sqrt(2);
        var tip = Half * Math.Sqrt(2);
        Place[] head =
        [
            new(5 - aside, 12 - aside), new(12, 5 - tip), new(19 + aside, 12 - aside),
            new(19 - aside, 12 + aside), new(12, 5 + tip), new(5 + aside, 12 + aside),
        ];
        Place[] shaft = [new(12 - Half, 5), new(12 + Half, 5), new(12 + Half, 19), new(12 - Half, 19)];

        var color = theme.OnField(field).Rgb;
        var step = size * 3 / 4;
        var picture = new Picture(size + (step * (trend.Count - 1)), size, theme.Field(field).Rgb);
        var (sin, cos) = (Math.Sin(trend.Degrees * Math.PI / 180), Math.Cos(trend.Degrees * Math.PI / 180));
        for (var i = 0; i < trend.Count; i++)
        {
            Place Turned(Place p)
            {
                var (x, y) = (p.X - 12, p.Y - 12);
                return new Place((((x * cos) - (y * sin) + 12) * size / 24) + (i * step), ((x * sin) + (y * cos) + 12) * size / 24);
            }

            picture.Fill([.. head.Select(Turned)], _ => color);
            picture.Fill([.. shaft.Select(Turned)], _ => color);
        }

        return picture;
    }

    private static void AddLimit(Picture picture, GraphLine? line, Rgb color, Plot plot, double scale)
    {
        if (line is not { } limit)
            return;
        var y = Math.Floor(plot.Down(limit.Y)) + 0.5;
        picture.Dashes(new Place(plot.Left, y), new Place(plot.Right, y), 4 * scale, 4 * scale, scale, new Ink(color, 0.6));
    }

    private static void AddOld(Picture picture, Place newest, double scale, Theme theme)
    {
        var color = theme.OnField(GlucoseField.Old).Rgb;
        for (double y = 0; y < newest.Y - (5 * scale); y += 5 * scale)
            picture.Line(new Place(newest.X, y), new Place(newest.X, y + (2 * scale)), 1.5 * scale, color);
        picture.Disc(newest, 6.5 * scale, color);
        picture.Disc(newest, 4.5 * scale, theme.Page.Rgb);
    }

    private static void AddNewest(Picture picture, Place newest, GlucoseField field, double drop, double scale, Theme theme)
    {
        var (from, to) = (theme.Field(field).Rgb, theme.Newest(field).Rgb);
        Rgb ColorOf(int row) => from.Towards(to, row / newest.Y);
        var half = 1.25 * scale;
        if (newest.Y > half * 2)
        {
            var side = Math.Min(drop / 2 * scale, Math.Min(newest.X, picture.Width - newest.X));
            var end = Math.Min(34 * scale, newest.Y * 0.75);
            picture.Fill(
            [
                .. Curve(side, half, end).Select(p => new Place(newest.X + p.X, p.Y)),
                new Place(newest.X + half, newest.Y), new Place(newest.X - half, newest.Y),
                .. Curve(side, half, end).Reverse().Select(p => new Place(newest.X - p.X, p.Y)),
            ], ColorOf);
        }

        picture.Disc(newest, 10 * scale, theme.Page.Rgb);
        picture.Disc(newest, 10 * scale, to, 0.22);
        picture.Disc(newest, 6.5 * scale, to);
    }

    /// <summary>One side of the drop: from the edge of the field inwards and down to the line.</summary>
    private static IEnumerable<Place> Curve(double side, double half, double end)
    {
        const int Steps = 24;
        for (var i = 0; i <= Steps; i++)
        {
            var t = i / (double)Steps;
            var (a, b, c, d) = ((1 - t) * (1 - t) * (1 - t), 3 * t * (1 - t) * (1 - t), 3 * t * t * (1 - t), t * t * t);
            yield return new Place(
                (a * side) + (b * (half + ((side - half) * 0.41))) + ((c + d) * half), (c * end * 0.26) + (d * end));
        }
    }
}
