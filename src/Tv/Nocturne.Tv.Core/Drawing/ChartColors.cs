using Nocturne.Tv.Core.Charts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>A color that what is behind it can show through.</summary>
/// <param name="Color">The color.</param>
/// <param name="Opacity">From 0 to 1.</param>
public readonly record struct Ink(Rgb Color, double Opacity = 1)
{
    public static implicit operator Ink(Oklch color) => new(color.Rgb);
}

/// <summary>The colors of the modes of a pump.</summary>
public sealed record PumpModeColors(
    Ink Automatic, Ink Limited, Ink Manual, Ink Boost, Ink EaseOff, Ink Sleep, Ink Exercise, Ink Suspended, Ink Off, Ink Liberty);

/// <summary>The colors of the alarms of a pump, by how serious they are.</summary>
public sealed record AlarmColors(Ink Alarm, Ink Hazard, Ink Warning, Ink Info);

/// <summary>The colors of the lines of the forecast.</summary>
public sealed record ForecastColors(Ink Main, Ink Iob, Ink ZeroTemp, Ink Uam, Ink Cob)
{
    public Ink Of(ForecastCurve curve) => curve switch
    {
        ForecastCurve.Iob => Iob,
        ForecastCurve.ZeroTemp => ZeroTemp,
        ForecastCurve.Uam => Uam,
        ForecastCurve.Cob => Cob,
        _ => Main,
    };
}

/// <summary>The colors of the insulin, the carbs and the events on the chart.</summary>
public sealed record ChartColors
{
    public required Ink Bolus { get; init; }

    /// <summary>The area of the scheduled basal.</summary>
    public required Ink Basal { get; init; }

    /// <summary>The area of a temporary basal.</summary>
    public required Ink TemporaryBasal { get; init; }

    public required Ink Iob { get; init; }
    public required Ink Carbs { get; init; }
    public required Ink Profile { get; init; }
    public required Ink Override { get; init; }
    public required PumpModeColors Modes { get; init; }
    public required AlarmColors Alarms { get; init; }
    public required ForecastColors Forecast { get; init; }

    // No theme has its own of these.
    public Ink ExtendedBolus { get; } = new Oklch(0.68, 0.16, 288);
    public Ink UnknownBasal { get; } = new Oklch(0.72, 0.02, 264);

    /// <summary>The color that the site names, or null for one that the web app has none for either.</summary>
    public Ink? Of(string name) => name switch
    {
        "pump-mode-automatic" => Modes.Automatic,
        "pump-mode-limited" => Modes.Limited,
        "pump-mode-manual" => Modes.Manual,
        "pump-mode-boost" => Modes.Boost,
        "pump-mode-ease-off" => Modes.EaseOff,
        "pump-mode-sleep" or "activity-sleep" => Modes.Sleep,
        "pump-mode-exercise" or "activity-exercise" => Modes.Exercise,
        "pump-mode-suspended" => Modes.Suspended,
        "pump-mode-off" => Modes.Off,
        "pump-mode-liberty" => Modes.Liberty,
        "system-event-alarm" => Alarms.Alarm,
        "system-event-hazard" => Alarms.Hazard,
        "system-event-warning" => Alarms.Warning,
        "system-event-info" => Alarms.Info,
        "chart-1" => Profile,
        "chart-2" => Override,
        _ => null,
    };
}
