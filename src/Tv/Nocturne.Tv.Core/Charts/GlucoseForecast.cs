using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Charts;

/// <summary>What a line of the forecast takes into account.</summary>
public enum ForecastCurve
{
    /// <summary>All of it, as the algorithm uses it.</summary>
    Main,

    /// <summary>The insulin on board alone.</summary>
    Iob,

    /// <summary>No basal from now on.</summary>
    ZeroTemp,

    /// <summary>A rise that no carbs explain.</summary>
    Uam,

    /// <summary>The carbs on board.</summary>
    Cob,
}

/// <summary>One line of the forecast.</summary>
/// <param name="Curve">What it takes into account.</param>
/// <param name="Strong">Whether it is the one to look at, and not one of those beside it.</param>
/// <param name="Points">The line.</param>
public sealed record ForecastLine(ForecastCurve Curve, bool Strong, IReadOnlyList<GlucosePoint> Points);

/// <summary>The lowest and the highest forecast for a time, in mg/dL.</summary>
public readonly record struct ForecastSpread(DateTimeOffset At, double Lowest, double Highest);

/// <summary>Where the site expects the glucose to go, the way the person who approved the TV has the web app show it.</summary>
/// <param name="Ahead">How far ahead it shows.</param>
/// <param name="IsEstimate">Whether it starts from a glucose that the sensor could not measure.</param>
public sealed record GlucoseForecast(TimeSpan Ahead, bool IsEstimate)
{
    /// <summary>The forecast as lines. Empty when it is shown as one area.</summary>
    public IReadOnlyList<ForecastLine> Lines { get; init; } = [];

    /// <summary>The forecast as one area. Empty when it is shown as lines.</summary>
    public IReadOnlyList<ForecastSpread> Cone { get; init; } = [];

    /// <summary>The time of the glucose it was made from.</summary>
    public DateTimeOffset? From =>
        Lines.SelectMany(l => l.Points.Take(1)).Select(p => (DateTimeOffset?)p.At).Concat(Cone.Take(1).Select(c => (DateTimeOffset?)c.At)).Min();

    /// <summary>The highest glucose in it up to <paramref name="until"/>, or null when there is none.</summary>
    internal double? HighestUntil(DateTimeOffset until) =>
        Lines.SelectMany(l => l.Points).Where(p => p.At <= until).Select(p => (double?)p.Mgdl)
            .Concat(Cone.Where(c => c.At <= until).Select(c => (double?)c.Highest)).DefaultIfEmpty().Max();
}
