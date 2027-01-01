using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;

namespace Nocturne.Tv.Core.Sites;

/// <summary>How someone has the web app show the forecast. What they did not choose is what the web app starts with.</summary>
internal sealed record ForecastPreferences : IReadFromJson
{
    public bool? Enabled { get; init; }
    public int? Minutes { get; init; }
    public string? DisplayMode { get; init; }

    public bool IsOn() => Enabled ?? true;

    public TimeSpan Ahead() => TimeSpan.FromMinutes(Minutes ?? 30);
}

internal sealed record ForecastAnswer : IReadFromJson
{
    public DateTimeOffset Timestamp { get; init; }
    public int IntervalMinutes { get; init; }
    public bool IsEstimate { get; init; }
    public ForecastCurves? Predictions { get; init; }

    /// <summary>The forecast as it is to be shown, or null when it has nothing of that.</summary>
    /// <param name="chosen">How to show it.</param>
    /// <param name="at">The time by the clock of the TV of one in the milliseconds of the site.</param>
    public GlucoseForecast? ToForecast(ForecastPreferences chosen, Func<long, DateTimeOffset> at)
    {
        var start = at(Timestamp.ToUnixTimeMilliseconds());
        var every = IntervalMinutes > 0 ? IntervalMinutes : 5;
        ForecastLine[] lines =
        [
            .. new[]
            {
                (ForecastCurve.Main, Predictions?.Default), (ForecastCurve.Iob, Predictions?.IobOnly), (ForecastCurve.ZeroTemp, Predictions?.ZeroTemp),
                (ForecastCurve.Uam, Predictions?.Uam), (ForecastCurve.Cob, Predictions?.Cob),
            }
                .Where(c => c.Item2 is { Length: > 0 })
                .Select(c => new ForecastLine(
                    c.Item1, Strong: true, [.. c.Item2!.Select((mgdl, i) => new GlucosePoint(start.AddMinutes(i * every), mgdl))])),
        ];
        ForecastLine[] Only(ForecastCurve curve) => [.. lines.Where(l => l.Curve == curve)];
        var shown = chosen.DisplayMode switch
        {
            "lines" => [.. lines.Select(l => l with { Strong = l.Curve == ForecastCurve.Main })],
            "main" => Only(ForecastCurve.Main),
            "iob" => Only(ForecastCurve.Iob),
            "zt" => Only(ForecastCurve.ZeroTemp),
            "uam" => Only(ForecastCurve.Uam),
            "cob" => Only(ForecastCurve.Cob),
            _ => [],
        };
        var forecast = new GlucoseForecast(chosen.Ahead(), IsEstimate)
        {
            Lines = shown,
            Cone = chosen.DisplayMode is null or "cone" ? ConeOf(lines) : [],
        };
        return forecast.Lines.Count + forecast.Cone.Count == 0 ? null : forecast;
    }

    /// <summary>The area around all the lines. As in the web app it is as long as the first of them.</summary>
    private static ForecastSpread[] ConeOf(ForecastLine[] lines)
    {
        if (lines.Length == 0)
            return [];
        return
        [
            .. lines[0].Points.Select((point, i) =>
            {
                var values = lines.Where(l => i < l.Points.Count).Select(l => l.Points[i].Mgdl).ToList();
                return new ForecastSpread(point.At, values.Min(), values.Max());
            }),
        ];
    }
}

internal sealed record ForecastCurves : IReadFromJson
{
    public double[]? Default { get; init; }
    public double[]? IobOnly { get; init; }
    public double[]? Uam { get; init; }
    public double[]? Cob { get; init; }
    public double[]? ZeroTemp { get; init; }
}
