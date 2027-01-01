namespace Nocturne.Tv.Core.Drawing;

/// <summary>A color without transparency.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    /// <summary>The color that is <paramref name="part"/> of the way to <paramref name="other"/>.</summary>
    public Rgb Towards(Rgb other, double part)
    {
        byte Mix(byte from, byte to) => (byte)(from + ((to - from) * Math.Max(0, Math.Min(1, part))) + 0.5);
        return new Rgb(Mix(R, other.R), Mix(G, other.G), Mix(B, other.B));
    }
}

/// <summary>A place in a picture, in pixels from its left and its top.</summary>
public readonly record struct Place(double X, double Y);

/// <summary>A picture drawn from shapes with smooth edges, which the views of the TV cannot do themselves.</summary>
public sealed class Picture
{
    /// <summary>How many lines are measured in each row of pixels.</summary>
    private const int Samples = 4;

    private static readonly Place[] Round =
        [.. Enumerable.Range(0, 32).Select(i => new Place(Math.Cos(i * Math.PI / 16), Math.Sin(i * Math.PI / 16)))];

    private readonly double[] _covered;

    public Picture(int width, int height, Rgb background)
    {
        (Width, Height, _covered) = (width, height, new double[width]);
        Pixels = new byte[width * height * 4];
        for (var i = 0; i < Pixels.Length; i += 4)
            (Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]) = (background.R, background.G, background.B, 255);
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Red, green, blue and opacity of each pixel, row by row.</summary>
    public byte[] Pixels { get; }

    /// <summary>
    /// What is white in this picture in the color <paramref name="ink"/>, and nothing where it is black, so that it can
    /// lie on a background that changes.
    /// </summary>
    public Picture CutOut(Rgb ink)
    {
        var picture = new Picture(Width, Height, ink);
        for (var i = 0; i < Pixels.Length; i += 4)
            picture.Pixels[i + 3] = Pixels[i];
        return picture;
    }

    public Rgb At(int x, int y)
    {
        var i = ((y * Width) + x) * 4;
        return new Rgb(Pixels[i], Pixels[i + 1], Pixels[i + 2]);
    }

    public void Disc(Place center, double radius, Rgb color, double opacity = 1) =>
        Fill([.. Round.Select(r => new Place(center.X + (r.X * radius), center.Y + (r.Y * radius)))], _ => color, opacity);

    public void Line(Place from, Place to, double width, Rgb color, double opacity = 1)
    {
        var (x, y) = (to.X - from.X, to.Y - from.Y);
        var length = Math.Sqrt((x * x) + (y * y));
        if (length == 0)
            return;
        var (sideX, sideY) = (-y / length * width / 2, x / length * width / 2);
        Fill(
        [
            new Place(from.X + sideX, from.Y + sideY), new Place(to.X + sideX, to.Y + sideY),
            new Place(to.X - sideX, to.Y - sideY), new Place(from.X - sideX, from.Y - sideY),
        ], _ => color, opacity);
    }

    /// <summary>Fills an upright rectangle. Its sides are on whole pixels, so that one beside another leaves no seam.</summary>
    public void Box(double left, double top, double right, double bottom, Ink ink)
    {
        for (var y = Math.Max(0, Whole(top)); y < Math.Min(Height, Whole(bottom)); y++)
        {
            for (var x = Math.Max(0, Whole(left)); x < Math.Min(Width, Whole(right)); x++)
                Blend(x, y, ink.Color, ink.Opacity);
        }
    }

    /// <summary>Fills an upright rectangle with slanted lines.</summary>
    /// <param name="left">Its left side.</param>
    /// <param name="top">Its upper side.</param>
    /// <param name="right">Its right side.</param>
    /// <param name="bottom">Its lower side.</param>
    /// <param name="apart">How far the lines are from each other.</param>
    /// <param name="width">How wide they are.</param>
    /// <param name="ink">Their color.</param>
    /// <param name="falling">Whether they go down to the right, and not up.</param>
    public void Hatch(double left, double top, double right, double bottom, double apart, double width, Ink ink, bool falling = false)
    {
        for (var start = left - (bottom - top); start < right; start += apart)
        {
            var (from, to) = (Math.Max(left, start), Math.Min(right, start + bottom - top));
            if (from >= to)
                continue;
            var (near, far) = (bottom - (from - start), bottom - (to - start));
            if (falling)
                Line(new Place(left + right - from, near), new Place(left + right - to, far), width, ink.Color, ink.Opacity);
            else
                Line(new Place(from, near), new Place(to, far), width, ink.Color, ink.Opacity);
        }
    }

    /// <summary>A line in pieces, level or upright.</summary>
    public void Dashes(Place from, Place to, double dash, double gap, double width, Ink ink)
    {
        var length = Math.Max(to.X - from.X, to.Y - from.Y);
        if (length <= 0)
            return;
        Place At(double along) =>
            new(from.X + ((to.X - from.X) * along / length), from.Y + ((to.Y - from.Y) * along / length));
        for (double at = 0; at < length; at += dash + gap)
            Line(At(at), At(Math.Min(length, at + dash)), width, ink.Color, ink.Opacity);
    }

    /// <summary>A line in pieces along several places.</summary>
    public void Dashes(IReadOnlyList<Place> places, double dash, double gap, double width, Ink ink)
    {
        var apart = dash + gap;
        double start = 0;
        for (var i = 1; i < places.Count; i++)
        {
            var (from, to) = (places[i - 1], places[i]);
            var length = Math.Sqrt(((to.X - from.X) * (to.X - from.X)) + ((to.Y - from.Y) * (to.Y - from.Y)));
            Place At(double along) => new(from.X + ((to.X - from.X) * along / length), from.Y + ((to.Y - from.Y) * along / length));
            var end = start + length;
            // Counted and not added up: a rest that is too small to add would never end, and the app would stand still.
            for (var piece = (int)(start / apart); piece * apart < end; piece++)
            {
                var (near, far) = (Math.Max(start, piece * apart), Math.Min(end, (piece * apart) + dash));
                if (near < far)
                    Line(At(near - start), At(far - start), width, ink.Color, ink.Opacity);
            }

            start = end;
        }
    }

    /// <summary>Fills a shape. What is outside the picture is left out.</summary>
    /// <param name="corners">The corners of the shape, in order.</param>
    /// <param name="colorOf">The color of each column of pixels.</param>
    /// <param name="opacity">From 0 to 1.</param>
    public void Fill(IReadOnlyList<Place> corners, Func<int, Rgb> colorOf, double opacity = 1)
    {
        var first = Math.Max(0, (int)Math.Floor(corners.Min(c => c.Y)));
        var last = Math.Min(Height - 1, (int)Math.Ceiling(corners.Max(c => c.Y)));
        var left = Math.Max(0, (int)Math.Floor(corners.Min(c => c.X)));
        var right = Math.Min(Width - 1, (int)Math.Ceiling(corners.Max(c => c.X)));
        if (left > right)
            return;

        var crossings = new List<double>();
        for (var row = first; row <= last; row++)
        {
            Array.Clear(_covered, left, right - left + 1);
            for (var sample = 0; sample < Samples; sample++)
            {
                Cross(corners, row + ((sample + 0.5) / Samples), crossings);
                for (var i = 0; i + 1 < crossings.Count; i += 2)
                    Cover(Math.Max(left, crossings[i]), Math.Min(right + 1, crossings[i + 1]));
            }

            for (var x = left; x <= right; x++)
            {
                if (_covered[x] > 0)
                    Blend(x, row, colorOf(x), Math.Min(1, _covered[x] / Samples) * opacity);
            }
        }
    }

    private static void Cross(IReadOnlyList<Place> corners, double y, List<double> crossings)
    {
        crossings.Clear();
        for (var i = 0; i < corners.Count; i++)
        {
            var (a, b) = (corners[i], corners[(i + 1) % corners.Count]);
            if (a.Y <= y != b.Y <= y)
                crossings.Add(a.X + ((y - a.Y) / (b.Y - a.Y) * (b.X - a.X)));
        }

        crossings.Sort();
    }

    private static int Whole(double place) => (int)Math.Floor(place + 0.5);

    private void Cover(double from, double to)
    {
        for (var x = (int)from; x < to; x++)
            _covered[x] += Math.Min(x + 1, to) - Math.Max(x, from);
    }

    private void Blend(int x, int y, Rgb color, double opacity)
    {
        var mixed = At(x, y).Towards(color, opacity);
        var i = ((y * Width) + x) * 4;
        (Pixels[i], Pixels[i + 1], Pixels[i + 2]) = (mixed.R, mixed.G, mixed.B);
    }
}
