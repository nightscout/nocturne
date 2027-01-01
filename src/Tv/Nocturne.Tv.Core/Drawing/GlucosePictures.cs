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
    public static Picture Graph(GlucoseGraph graph, GlucoseField field, int width, int height, Plot plot, double scale)
    {
        var picture = new Picture(width, height, GlucoseColors.Page);
        AddLimit(picture, graph.Low, GlucoseField.Low, plot, scale);
        AddLimit(picture, graph.High, GlucoseField.High, plot, scale);
        if (graph.Dots.Count == 0)
            return picture;

        var places = graph.Dots.Select(d => new Place(plot.Across(d.X), plot.Down(d.Y))).ToList();
        var newest = places[places.Count - 1];
        var old = field is GlucoseField.Old or GlucoseField.None;
        if (old)
            AddHatch(picture, newest.X, plot, scale);

        var dot = (graph.Dots.Count > MostDots ? 1.25 : 2.5) * scale;
        for (var i = 0; i < places.Count; i++)
        {
            if (i > 0 && !graph.Dots[i].AfterGap)
                picture.Line(places[i - 1], places[i], 2.5 * scale, graph.Dots[i].Color);
            picture.Disc(places[i], dot, graph.Dots[i].Color);
        }

        if (old)
            AddOld(picture, newest, scale);
        else
            AddNewest(picture, newest, field, scale);
        return picture;
    }

    /// <summary>The arrow of a trend, or the two or three of them for a faster one.</summary>
    /// <param name="trend">The trend.</param>
    /// <param name="size">How high and wide one arrow is.</param>
    /// <param name="field">The field it is on.</param>
    /// <param name="color">Its color.</param>
    public static Picture Arrow(TrendArrow trend, int size, GlucoseField field, Rgb color)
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

        var step = size * 3 / 4;
        var picture = new Picture(size + (step * (trend.Count - 1)), size, GlucoseColors.Field(field));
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

    private static void AddLimit(Picture picture, GraphLine? line, GlucoseField field, Plot plot, double scale)
    {
        if (line is not { } limit)
            return;
        var y = Math.Floor(plot.Down(limit.Y)) + 0.5;
        for (double x = plot.Left; x < plot.Right; x += 8 * scale)
            picture.Line(new Place(x, y), new Place(Math.Min(plot.Right, x + (4 * scale)), y), scale, GlucoseColors.Limit(field), 0.6);
    }

    /// <summary>Marks the time since the newest glucose, of which nothing is known.</summary>
    private static void AddHatch(Picture picture, double from, Plot plot, double scale)
    {
        for (var start = from - (plot.Bottom - plot.Top); start < plot.Right; start += 7 * scale)
        {
            // Each line goes up to the right from the bottom of the graph, and is cut at its sides.
            var (left, right) = (Math.Max(from, start), Math.Min(plot.Right, start + plot.Bottom - plot.Top));
            if (left < right)
                picture.Line(new Place(left, plot.Bottom - (left - start)), new Place(right, plot.Bottom - (right - start)), scale / 2, GlucoseColors.Neutral, 0.4);
        }
    }

    private static void AddOld(Picture picture, Place newest, double scale)
    {
        for (double y = 0; y < newest.Y - (5 * scale); y += 5 * scale)
            picture.Line(new Place(newest.X, y), new Place(newest.X, y + (2 * scale)), 1.5 * scale, GlucoseColors.Old);
        picture.Disc(newest, 6.5 * scale, GlucoseColors.Old);
        picture.Disc(newest, 4.5 * scale, GlucoseColors.Page);
    }

    private static void AddNewest(Picture picture, Place newest, GlucoseField field, double scale)
    {
        var (from, to) = (GlucoseColors.Field(field), GlucoseColors.Newest(field));
        Rgb ColorOf(int row) => from.Towards(to, row / newest.Y);
        var half = 1.25 * scale;
        if (newest.Y > half * 2)
        {
            var side = Math.Min(30 * scale, Math.Min(newest.X, picture.Width - newest.X));
            var end = Math.Min(34 * scale, newest.Y * 0.75);
            picture.Fill(
            [
                .. Curve(side, half, end).Select(p => new Place(newest.X + p.X, p.Y)),
                new Place(newest.X + half, newest.Y), new Place(newest.X - half, newest.Y),
                .. Curve(side, half, end).Reverse().Select(p => new Place(newest.X - p.X, p.Y)),
            ], ColorOf);
        }

        picture.Disc(newest, 10 * scale, GlucoseColors.Page);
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
