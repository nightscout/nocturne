namespace Nocturne.Tv.Core.Drawing;

/// <summary>A color as the stylesheets of the web app write it.</summary>
/// <param name="Lightness">From 0 to 1.</param>
/// <param name="Chroma">How strong it is; 0 is grey.</param>
/// <param name="Hue">In degrees.</param>
public readonly record struct Oklch(double Lightness, double Chroma, double Hue)
{
    public Rgb Rgb
    {
        get
        {
            var (a, b) = (Chroma * Math.Cos(Hue * Math.PI / 180), Chroma * Math.Sin(Hue * Math.PI / 180));
            var l = Math.Pow(Lightness + (0.3963377774 * a) + (0.2158037573 * b), 3);
            var m = Math.Pow(Lightness - (0.1055613458 * a) - (0.0638541728 * b), 3);
            var s = Math.Pow(Lightness - (0.0894841775 * a) - (1.2914855480 * b), 3);
            return new Rgb(
                Channel((4.0767416621 * l) - (3.3077115913 * m) + (0.2309699292 * s)),
                Channel((-1.2684380046 * l) + (2.6097574011 * m) - (0.3413193965 * s)),
                Channel((-0.0041960863 * l) - (0.7034186147 * m) + (1.7076147010 * s)));
        }
    }

    /// <summary>The color that is <paramref name="part"/> of the way to <paramref name="other"/>, by the shorter way round the hues.</summary>
    public Oklch Towards(Oklch other, double part)
    {
        double Between(double from, double to) => from + ((to - from) * part);
        var turn = other.Hue - Hue;
        turn -= 360 * Math.Round(turn / 360);
        return new Oklch(Between(Lightness, other.Lightness), Between(Chroma, other.Chroma), Hue + (turn * part));
    }

    private static byte Channel(double linear)
    {
        var value = linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)((Math.Max(0, Math.Min(1, value)) * 255) + 0.5);
    }
}
