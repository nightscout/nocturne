using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>A color for each range of the glucose.</summary>
public sealed record RangeColors(Oklch VeryLow, Oklch Low, Oklch InRange, Oklch High, Oklch VeryHigh)
{
    public Oklch? Of(GlucoseField field) => field switch
    {
        GlucoseField.VeryLow => VeryLow,
        GlucoseField.Low => Low,
        GlucoseField.InRange => InRange,
        GlucoseField.High => High,
        GlucoseField.VeryHigh => VeryHigh,
        _ => null,
    };
}

/// <summary>
/// The colors of the app's own screen: those of the web app on a dark page, in the color theme and with the glucose
/// range palette that the person who approved the TV chose there. They come from its stylesheets, nocturne-theme.css and
/// its neighbors and range-palette.css, and have to follow a change there.
/// </summary>
public sealed record Theme
{
    private static readonly PumpModeColors NocturneModes = new PumpModeColors(
        Automatic: new Oklch(0.6, 0.118, 184.704), Limited: new Oklch(0.7, 0.12, 220), Manual: new Oklch(0.6, 0.03, 270), Boost: new Oklch(0.7, 0.2, 50),
        EaseOff: new Oklch(0.65, 0.15, 100), Sleep: new Oklch(0.5, 0.1, 280), Exercise: new Oklch(0.65, 0.18, 140), Suspended: new Oklch(0.6, 0.22, 30),
        Off: new Oklch(0.4, 0.05, 270), Liberty: new Oklch(0.65, 0.13, 200));

    private static readonly AlarmColors NocturneAlarms = new AlarmColors(new Oklch(0.577, 0.245, 27.325), new Oklch(0.646, 0.222, 41.116), new Oklch(0.769, 0.188, 70.08), new Oklch(0.6, 0.118, 184.704));

    private static readonly Oklch ForecastMain = new(0.714, 0.203, 305.504);

    /// <summary>The web app's own theme, which also shows while nobody is connected.</summary>
    public static readonly Theme Nocturne = new()
    {
        Page = new(0.13, 0.028, 261.692), Side = new(0.21, 0.034, 264.665), Row = new(0.278, 0.033, 256.848),
        Text = new(0.985, 0.002, 247.839), Muted = new(0.707, 0.022, 261.325),
        Selected = new(0.928, 0.006, 264.531), OnSelected = new(0.21, 0.034, 264.665),
        Ranges = new(new(0.577, 0.245, 27.325), new(0.646, 0.222, 41.116), new(0.6, 0.118, 184.704), new(0.65, 0.18, 270), new(0.55, 0.25, 15)),
        Chart = new ChartColors
        {
            Bolus = new(new Rgb(30, 150, 252)), Basal = new(new Oklch(0.75, 0.134, 248.6).Rgb, 0.35), TemporaryBasal = new(new Oklch(0.75, 0.134, 248.6).Rgb, 0.9),
            Iob = new(new Rgb(60, 160, 255), 0.8), Carbs = new Oklch(0.769, 0.188, 70.08), Profile = new Oklch(0.62, 0.198, 39.159), Override = new Oklch(0.66, 0.117, 184.521),
            Forecast = new(ForecastMain, new Oklch(0.6, 0.18, 258), new Oklch(0.75, 0.15, 195), new Oklch(0.75, 0.12, 85), new Oklch(0.7, 0.18, 50)),
            Modes = NocturneModes,
            Alarms = NocturneAlarms,
        },
    };

    private static readonly Theme Trio = new()
    {
        Page = new(0.15, 0.02, 264), Side = new(0.18, 0.02, 264), Row = new(0.25, 0.02, 264),
        Text = new(0.98, 0.005, 264), Muted = new(0.6, 0.02, 264),
        Selected = new(0.65, 0.15, 264), OnSelected = new(0.15, 0.02, 264),
        Ranges = Traffic(red: new(0.653, 0.183, 23.7), yellow: new(0.847, 0.152, 80.9), green: new(0.781, 0.123, 156.5)),
        Chart = new ChartColors
        {
            Bolus = new(new Rgb(30, 150, 252)), Basal = new(new Rgb(30, 150, 252), 0.5), TemporaryBasal = new(new Rgb(30, 150, 252)),
            Iob = new(new Rgb(30, 150, 252), 0.5), Carbs = new(new Rgb(255, 240, 23)), Profile = new(new Rgb(30, 150, 252)), Override = new(new Rgb(111, 207, 151)),
            Forecast = new(ForecastMain, new(new Rgb(30, 150, 252)), new(new Rgb(113, 97, 239)), new(new Rgb(255, 132, 69)), new(new Rgb(255, 240, 23))),
            Modes = NocturneModes,
            Alarms = NocturneAlarms,
        },
    };

    private static readonly Theme Aaps = new()
    {
        Page = new(0.12, 0.01, 280), Side = new(0.16, 0.012, 280), Row = new(0.22, 0.015, 280),
        Text = new(0.95, 0.005, 250), Muted = new(0.6, 0.02, 240),
        Selected = new(0.72, 0.1, 230), OnSelected = new(0.15, 0.02, 280),
        Ranges = Traffic(red: new(0.55, 0.25, 29), yellow: new(0.8, 0.2, 100), green: new(0.75, 0.3, 142)),
        Chart = new ChartColors
        {
            Bolus = new(new Rgb(51, 120, 197)), Basal = new(new Rgb(150, 202, 242), 0.4), TemporaryBasal = new(new Rgb(23, 222, 202), 0.5),
            Iob = new(new Rgb(150, 202, 242), 0.6), Carbs = new Oklch(0.75, 0.17, 60), Profile = new(new Rgb(150, 202, 242)), Override = new(new Rgb(23, 222, 202)),
            Forecast = new(ForecastMain, new(new Rgb(51, 120, 197)), new(new Rgb(64, 187, 170)), new(new Rgb(201, 189, 96)), new(new Rgb(251, 140, 0))),
            Modes = new PumpModeColors(
                Automatic: new Oklch(0.75, 0.3, 142), Limited: new Oklch(0.6, 0.12, 240), Manual: new Oklch(0.55, 0.02, 240), Boost: new Oklch(0.7, 0.18, 60),
                EaseOff: new Oklch(0.72, 0.15, 100), Sleep: new Oklch(0.45, 0.12, 290), Exercise: new Oklch(0.6, 0.14, 175), Suspended: new Oklch(0.55, 0.25, 29),
                Off: new Oklch(0.4, 0.02, 240), Liberty: new Oklch(0.65, 0.13, 200)),
            Alarms = new AlarmColors(new Oklch(0.55, 0.25, 29), new Oklch(0.7, 0.18, 60), new Oklch(0.8, 0.2, 100), new Oklch(0.75, 0.3, 142)),
        },
    };

    private static readonly Theme Classic = new()
    {
        Page = new(0, 0, 0), Side = new(0.06, 0.003, 250), Row = new(0.22, 0.005, 250),
        Text = new(0.78, 0.005, 250), Muted = new(0.55, 0.005, 250),
        Selected = new(0.78, 0.005, 250), OnSelected = new(0, 0, 0),
        Ranges = Traffic(red: new(0.55, 0.25, 29), yellow: new(0.9, 0.18, 105), green: new(0.8, 0.35, 142)),
        Chart = new ChartColors
        {
            Bolus = new(new Rgb(0, 153, 255)), Basal = new(new Rgb(0, 153, 255), 0.4), TemporaryBasal = new(new Rgb(0, 153, 255), 0.3),
            Iob = new(new Rgb(0, 153, 255), 0.6), Carbs = new Oklch(0.75, 0.17, 60), Profile = new(new Rgb(0, 153, 255)), Override = new Oklch(0.8, 0.35, 142),
            Forecast = new(ForecastMain, new(new Rgb(30, 136, 229)), new(new Rgb(0, 210, 210)), new(new Rgb(201, 189, 96)), new(new Rgb(251, 140, 0))),
            Modes = new PumpModeColors(
                Automatic: new Oklch(0.8, 0.35, 142), Limited: new Oklch(0.6, 0.15, 240), Manual: new Oklch(0.55, 0.01, 250), Boost: new Oklch(0.7, 0.18, 60),
                EaseOff: new Oklch(0.75, 0.15, 105), Sleep: new Oklch(0.5, 0.12, 290), Exercise: new Oklch(0.6, 0.15, 195), Suspended: new Oklch(0.55, 0.25, 29),
                Off: new Oklch(0.4, 0.01, 250), Liberty: new Oklch(0.7, 0.13, 200)),
            Alarms = new AlarmColors(new Oklch(0.55, 0.25, 29), new Oklch(0.7, 0.18, 60), new Oklch(0.9, 0.18, 105), new Oklch(0.8, 0.35, 142)),
        },
    };

    private static readonly Theme Nightscout = new()
    {
        Page = new(0, 0, 0), Side = new(0, 0, 0), Row = new(0.321, 0, 0),
        Text = new(0.798, 0, 0), Muted = new(0.6, 0, 0),
        Selected = new(0.798, 0, 0), OnSelected = new(0, 0, 0),
        Ranges = Traffic(red: new(0.628, 0.258, 29.2), yellow: new(0.968, 0.211, 109.8), green: new(0.875, 0.284, 140.3)),
        NewestLightness = 0.62,
        Chart = new ChartColors
        {
            Bolus = new(new Rgb(0, 153, 255)), Basal = new(new Rgb(0, 153, 255), 0.1), TemporaryBasal = new(new Rgb(0, 153, 255), 0.2),
            Iob = new(new Rgb(0, 153, 255), 0.6), Carbs = new(new Rgb(255, 255, 255)), Profile = new(new Rgb(0, 153, 255)), Override = new(new Rgb(76, 255, 0)),
            Forecast = new(new(new Rgb(255, 0, 255)), new(new Rgb(30, 136, 229)), new(new Rgb(0, 210, 210)), new(new Rgb(201, 189, 96)), new(new Rgb(251, 140, 0))),
            Modes = new PumpModeColors(
                Automatic: new(new Rgb(76, 255, 0)), Limited: new(new Rgb(33, 150, 243)), Manual: new(new Rgb(128, 128, 128)), Boost: new(new Rgb(251, 140, 0)),
                EaseOff: new(new Rgb(201, 189, 96)), Sleep: new(new Rgb(142, 68, 173)), Exercise: new(new Rgb(238, 130, 238)), Suspended: new(new Rgb(255, 0, 0)),
                Off: new(new Rgb(85, 85, 85)), Liberty: new(new Rgb(0, 210, 210))),
            Alarms = new AlarmColors(new(new Rgb(255, 0, 0)), new(new Rgb(251, 140, 0)), new(new Rgb(255, 255, 0)), new(new Rgb(76, 255, 0))),
        },
    };

    private static readonly Oklch OldLine = new(0.8, 0.015, 264);
    private static readonly Oklch DarkInk = new(0.21, 0.034, 264.665);
    private static readonly Oklch LightInk = new(0.97, 0.01, 200);

    /// <summary>The mg/dL, and the color there. Between two of them the color changes evenly.</summary>
    private static readonly (double Mgdl, Oklch Color)[] Spectrum =
    [
        (40, new(0.58, 0.22, 25)), (55, new(0.62, 0.2, 40)), (70, new(0.78, 0.18, 85)), (90, new(0.74, 0.16, 150)),
        (120, new(0.72, 0.15, 175)), (150, new(0.72, 0.16, 200)), (180, new(0.7, 0.17, 235)), (220, new(0.65, 0.18, 275)),
        (260, new(0.62, 0.2, 310)), (320, new(0.58, 0.22, 340)),
    ];

    /// <summary>The background.</summary>
    public required Oklch Page { get; init; }

    /// <summary>The column beside the glucose.</summary>
    public required Oklch Side { get; init; }

    public required Oklch Row { get; init; }
    public required Oklch Text { get; init; }
    public required Oklch Muted { get; init; }

    /// <summary>The row the remote is on.</summary>
    public required Oklch Selected { get; init; }

    public required Oklch OnSelected { get; init; }
    public required RangeColors Ranges { get; init; }
    public required ChartColors Chart { get; init; }

    /// <summary>Whether the palette with more distinct colors was chosen, which is called "clarity" in the preferences.</summary>
    public bool Distinct { get; private init; }

    /// <summary>The lightness the newest glucose has at least, where the theme sets its own.</summary>
    private double? NewestLightness { get; init; }

    /// <summary>The colors for the preferences of a person. What the TV does not know is shown as the default.</summary>
    public static Theme Of(string? colorTheme, string? rangePalette)
    {
        var theme = colorTheme switch
        {
            "trio" => Trio,
            "aaps" => Aaps,
            "classic" => Classic,
            "nightscout" => Nightscout,
            _ => Nocturne,
        };
        if (rangePalette != "clarity")
            return theme;
        // On a dark page the Nightscout theme keeps its own.
        return theme with
        {
            Distinct = true,
            Ranges = theme == Nightscout ? theme.Ranges : theme.Ranges with
            {
                VeryLow = new(0.42, 0.15, 18), Low = new(0.6, 0.22, 27), High = new(0.86, 0.17, 95), VeryHigh = new(0.72, 0.18, 55),
            },
        };
    }

    /// <summary>The field behind the glucose.</summary>
    public Oklch Field(GlucoseField field)
    {
        if (OwnFields)
        {
            switch (field)
            {
                case GlucoseField.VeryLow: return new(0.35, 0.12, 18);
                case GlucoseField.Low: return new(0.55, 0.185, 27);
                case GlucoseField.High: return new(0.64, 0.13, 85);
                case GlucoseField.VeryHigh: return new(0.45, 0.105, 55);
            }
        }

        Oklch Darker(Oklch color, double lightness, double chroma) => new(lightness, color.Chroma * chroma, color.Hue);
        return field switch
        {
            GlucoseField.VeryLow => Darker(Ranges.VeryLow, 0.42, 0.67),
            GlucoseField.Low => Darker(Ranges.Low, 0.46, 0.68),
            GlucoseField.InRange => Darker(Ranges.InRange, 0.4, 0.68),
            GlucoseField.High => Darker(Ranges.High, 0.42, 0.92),
            GlucoseField.VeryHigh => Darker(Ranges.VeryHigh, 0.41, 0.66),
            GlucoseField.RangeNotKnown => new(0.32, 0.065, 266),
            GlucoseField.Old => new(0.33, 0.024, 262),
            _ => new(0.265, 0.026, 262),
        };
    }

    /// <summary>The text on a field.</summary>
    public Oklch OnField(GlucoseField field) =>
        field is GlucoseField.Old or GlucoseField.None ? OldLine
        : OwnFields && field == GlucoseField.High ? DarkInk
        : LightInk;

    /// <summary>The name and the state on a field, which stay clear on a grey one.</summary>
    public Oklch StrongOnField(GlucoseField field) =>
        field is GlucoseField.Old or GlucoseField.None ? new(0.96, 0.005, 264) : OnField(field);

    /// <summary>The newest glucose on the graph, and the end of the line to it.</summary>
    public Oklch Newest(GlucoseField field)
    {
        if (OwnFields && field == GlucoseField.VeryLow)
            return new(0.84, 0.09, 18);
        if (Ranges.Of(field) is not { } color)
            return OldLine;
        var least = NewestLightness ?? (field is GlucoseField.Low or GlucoseField.High ? 0.76 : 0.7);
        return color with { Lightness = Math.Max(color.Lightness, least) };
    }

    /// <summary>A glucose on the graph. Without limits no color says that it is low or high.</summary>
    public Oklch Of(double mgdl, GlucoseLimits? limits)
    {
        if (limits is null)
            return Muted;
        if (!Distinct)
            return Blend(mgdl, Spectrum);
        return Blend(mgdl,
        [
            .. new[]
            {
                (limits.VeryLow, Ranges.VeryLow), (limits.Low, Ranges.Low), ((limits.Low + limits.High) / 2, Ranges.InRange),
                (limits.High, Ranges.High), (limits.VeryHigh, Ranges.VeryHigh),
            }.OrderBy(s => s.Item1),
        ]);
    }

    /// <summary>Whether the distinct palette is in use and has fields of its own.</summary>
    private bool OwnFields => Distinct && Ranges != Nightscout.Ranges;

    private static Oklch Blend(double mgdl, (double Mgdl, Oklch Color)[] stops)
    {
        var above = Array.FindIndex(stops, s => mgdl <= s.Mgdl);
        if (above <= 0)
            return stops[above == 0 ? 0 : stops.Length - 1].Color;
        var (from, to) = (stops[above - 1], stops[above]);
        return from.Color.Towards(to.Color, (mgdl - from.Mgdl) / (to.Mgdl - from.Mgdl));
    }

    private static RangeColors Traffic(Oklch red, Oklch yellow, Oklch green) => new(red, yellow, green, yellow, red);
}
