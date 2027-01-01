using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>The colors of the glucose, which are those of the web app on a dark page.</summary>
public static class GlucoseColors
{
    /// <summary>The page that the graph is on.</summary>
    public static readonly Rgb Page = Rgb.Of(0x030712);

    /// <summary>A graph whose limits are not known, and the numbers beside it.</summary>
    public static readonly Rgb Neutral = Rgb.Of(0x99A1AF);

    /// <summary>The line to a glucose that is old.</summary>
    public static readonly Rgb Old = Rgb.Of(0xB9BEC8);

    /// <summary>The mg/dL, and the hue, chroma and lightness there. Between two of them the color changes evenly.</summary>
    private static readonly (double Mgdl, double Hue, double Chroma, double Lightness)[] Spectrum =
    [
        (40, 25, 0.22, 0.58), (55, 40, 0.2, 0.62), (70, 85, 0.18, 0.78), (90, 150, 0.16, 0.74), (120, 175, 0.15, 0.72),
        (150, 200, 0.16, 0.72), (180, 235, 0.17, 0.7), (220, 275, 0.18, 0.65), (260, 310, 0.2, 0.62), (320, 340, 0.22, 0.58),
    ];

    /// <summary>The field behind the glucose.</summary>
    public static Rgb Field(GlucoseField field) => Rgb.Of(field switch
    {
        GlucoseField.VeryLow => 0x920C10,
        GlucoseField.Low => 0x992F00,
        GlucoseField.InRange => 0x00554D,
        GlucoseField.High => 0x2D3FA5,
        GlucoseField.VeryHigh => 0x8E002C,
        GlucoseField.RangeNotKnown => 0x233154,
        GlucoseField.Old => 0x2F3642,
        _ => 0x1E2532,
    });

    /// <summary>The newest glucose on the graph.</summary>
    public static Rgb Newest(GlucoseField field) => field switch
    {
        GlucoseField.VeryLow => Rgb.Of(0xFF493D),
        GlucoseField.Low => Rgb.Of(0xFF713D),
        GlucoseField.InRange => Rgb.Of(0x3BB4A6),
        GlucoseField.High => Rgb.Of(0x86A7FF),
        GlucoseField.VeryHigh => Rgb.Of(0xFF396A),
        _ => Old,
    };

    /// <summary>The line across the graph where low or high begins.</summary>
    public static Rgb Limit(GlucoseField field) => Rgb.Of(field == GlucoseField.Low ? 0xF54900 : 0x6684FB);

    /// <summary>A glucose on the graph.</summary>
    public static Rgb Of(double mgdl)
    {
        var above = Array.FindIndex(Spectrum, s => s.Mgdl >= mgdl);
        if (above <= 0)
            return Oklch(Spectrum[above == 0 ? 0 : Spectrum.Length - 1]);
        var (a, b) = (Spectrum[above - 1], Spectrum[above]);
        var part = (mgdl - a.Mgdl) / (b.Mgdl - a.Mgdl);
        double Between(double from, double to) => from + ((to - from) * part);
        return Oklch((mgdl, Between(a.Hue, b.Hue), Between(a.Chroma, b.Chroma), Between(a.Lightness, b.Lightness)));
    }

    private static Rgb Oklch((double Mgdl, double Hue, double Chroma, double Lightness) color)
    {
        var (a, b) = (color.Chroma * Math.Cos(color.Hue * Math.PI / 180), color.Chroma * Math.Sin(color.Hue * Math.PI / 180));
        var l = Math.Pow(color.Lightness + (0.3963377774 * a) + (0.2158037573 * b), 3);
        var m = Math.Pow(color.Lightness - (0.1055613458 * a) - (0.0638541728 * b), 3);
        var s = Math.Pow(color.Lightness - (0.0894841775 * a) - (1.2914855480 * b), 3);
        return new Rgb(
            Channel((4.0767416621 * l) - (3.3077115913 * m) + (0.2309699292 * s)),
            Channel((-1.2684380046 * l) + (2.6097574011 * m) - (0.3413193965 * s)),
            Channel((-0.0041960863 * l) - (0.7034186147 * m) + (1.7076147010 * s)));
    }

    private static byte Channel(double linear)
    {
        var value = linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)((Math.Max(0, Math.Min(1, value)) * 255) + 0.5);
    }
}
