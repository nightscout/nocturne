using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>Where the graph is in its picture, in pixels.</summary>
public readonly record struct Plot(int Left, int Top, int Right, int Bottom)
{
    public double Across(double x) => Left + (x * (Right - Left));

    public double Down(double y) => Top + (y * (Bottom - Top));
}

/// <summary>The left side of the field beside a graph, without the round corners, in pixels of the picture.</summary>
public readonly record struct FieldSide(double X, double Top, double Bottom);

/// <summary>Draws the graph and the arrow of the web app's glucose field.</summary>
public static class GlucosePictures
{
    /// <summary>With more dots than this they would touch, and the line says the same.</summary>
    private const int MostDots = 120;

    /// <summary>
    /// The graph beside a field. The color of the field runs from its left side, as high as the newest glucose, into a
    /// line to it. To an old one the line is dotted.
    /// </summary>
    /// <param name="graph">The graph, or null when there is none to draw.</param>
    /// <param name="field">The field.</param>
    /// <param name="width">How wide the picture is.</param>
    /// <param name="height">How high it is.</param>
    /// <param name="plot">Where the graph is in it.</param>
    /// <param name="side">Where the field is.</param>
    /// <param name="scale">How many pixels of the TV stand for one of the web app.</param>
    /// <param name="theme">The colors.</param>
    public static Picture Graph(
        GlucoseGraph? graph, GlucoseField field, int width, int height, Plot plot, FieldSide side, double scale, Theme theme)
    {
        var picture = new Picture(width, height, theme.Page.Rgb);
        if (graph is null)
            AddUnknown(picture, plot.Left, 0.3, plot, scale, theme);
        else
            Add(picture, graph, field, plot, side, scale, theme);
        return picture;
    }

    /// <summary>Where the newest glucose is in the picture, or null when there is none.</summary>
    public static Place? Newest(GlucoseGraph? graph, Plot plot) =>
        graph is { Dots: { Count: > 0 } dots } ? new Place(plot.Across(dots[dots.Count - 1].X), plot.Down(dots[dots.Count - 1].Y)) : null;

    /// <inheritdoc cref="Graph"/>
    /// <param name="hasForecast">
    /// Whether a forecast is beside the newest glucose. The line from the field then ends before it: a level line through
    /// it would look like a forecast too.
    /// </param>
    internal static void Add(
        Picture picture, GlucoseGraph graph, GlucoseField field, Plot plot, FieldSide side, double scale, Theme theme, bool hasForecast = false)
    {
        AddLimit(picture, graph.Low, theme.Ranges.Low.Rgb, plot, scale);
        AddLimit(picture, graph.High, theme.Ranges.High.Rgb, plot, scale);
        if (graph.Dots.Count == 0)
        {
            AddUnknown(picture, plot.Left, 0.3, plot, scale, theme);
            return;
        }

        var places = graph.Dots.Select(d => new Place(plot.Across(d.X), plot.Down(d.Y))).ToList();
        var newest = places[places.Count - 1];
        var old = field is GlucoseField.Old or GlucoseField.None;
        if (old)
            AddUnknown(picture, newest.X, 0.4, plot, scale, theme);

        var dot = (graph.Dots.Count > MostDots ? 1.25 : 2.5) * scale;
        for (var i = 0; i < places.Count; i++)
        {
            if (i > 0 && !graph.Dots[i].AfterGap)
                picture.Line(places[i - 1], places[i], 2.5 * scale, graph.Dots[i].Color);
            picture.Disc(places[i], dot, graph.Dots[i].Color);
        }

        // As high as the glucose, or as near to it as the field goes. From there the line turns to it.
        var half = 1.25 * scale;
        var level = Math.Max(side.Top + half, Math.Min(side.Bottom - half, newest.Y));
        if (old)
            AddOld(picture, newest, level, side, scale, theme);
        else
            AddNewest(picture, newest, hasForecast ? plot.Right + (6 * scale) : newest.X, level, field, side, scale, theme);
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

        var step = size * 3 / 4;
        var white = new Rgb(255, 255, 255);
        var picture = new Picture(size + (step * (trend.Count - 1)), size, new Rgb(0, 0, 0));
        var (sin, cos) = (Math.Sin(trend.Degrees * Math.PI / 180), Math.Cos(trend.Degrees * Math.PI / 180));
        for (var i = 0; i < trend.Count; i++)
        {
            Place Turned(Place p)
            {
                var (x, y) = (p.X - 12, p.Y - 12);
                return new Place((((x * cos) - (y * sin) + 12) * size / 24) + (i * step), ((x * sin) + (y * cos) + 12) * size / 24);
            }

            picture.Fill([.. head.Select(Turned)], _ => white);
            picture.Fill([.. shaft.Select(Turned)], _ => white);
        }

        return picture.CutOut(theme.OnField(field).Rgb);
    }

    private static void AddLimit(Picture picture, GraphLine? line, Rgb color, Plot plot, double scale)
    {
        if (line is not { } limit)
            return;
        var y = Math.Floor(plot.Down(limit.Y)) + 0.5;
        picture.Dashes(new Place(plot.Left, y), new Place(plot.Right, y), 4 * scale, 4 * scale, scale, new Ink(color, 0.6));
    }

    /// <summary>A time of which nothing is known.</summary>
    private static void AddUnknown(Picture picture, double from, double opacity, Plot plot, double scale, Theme theme) =>
        picture.Hatch(from, plot.Top, plot.Right, plot.Bottom, 7 * scale, scale / 2, new Ink(theme.Muted.Rgb, opacity));

    private static void AddOld(Picture picture, Place newest, double level, FieldSide side, double scale, Theme theme)
    {
        var color = theme.OnField(GlucoseField.Old).Rgb;
        void Dots(Place from, Place to) => picture.Dashes(from, to, 2 * scale, 3 * scale, 1.5 * scale, new Ink(color));
        Dots(newest with { Y = level }, new Place(side.X, level));
        Dots(newest with { Y = Math.Min(level, newest.Y) }, newest with { Y = Math.Max(level, newest.Y) });
        picture.Disc(newest, 6.5 * scale, color);
        picture.Disc(newest, 4.5 * scale, theme.Page.Rgb);
    }

    private static void AddNewest(
        Picture picture, Place newest, double tip, double level, GlucoseField field, FieldSide side, double scale, Theme theme)
    {
        var (from, to) = (theme.Field(field).Rgb, theme.Newest(field).Rgb);
        var half = 1.25 * scale;
        var length = side.X - tip;
        if (length > half * 2)
        {
            var wide = Math.Max(half, Math.Min(30 * scale, Math.Min(level - side.Top, side.Bottom - level)));
            var end = Math.Min(34 * scale, length * 0.75);
            picture.Fill(
            [
                .. Curve(wide, half, end).Select(p => new Place(side.X - p.Y, level - p.X)),
                new Place(tip - half, level - half), new Place(tip - half, level + half),
                .. Curve(wide, half, end).Reverse().Select(p => new Place(side.X - p.Y, level + p.X)),
            ], column => to.Towards(from, (column + 1 - tip) / length));
        }

        picture.Line(new Place(tip, level), newest with { X = tip }, half * 2, to);
        picture.Disc(newest, 10 * scale, theme.Page.Rgb);
        picture.Disc(newest, 10 * scale, to, 0.22);
        picture.Disc(newest, 6.5 * scale, to);
    }

    /// <summary>One side of the drop: from the side of the field inwards and along to the line.</summary>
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
