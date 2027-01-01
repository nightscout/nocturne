using Nocturne.Tv.Core.Drawing;

namespace Nocturne.Tv.Core.Alerts;

/// <summary>One measured glucose.</summary>
/// <param name="At">When it was measured, by the clock of the TV.</param>
/// <param name="Mgdl">What it was.</param>
public readonly record struct GlucosePoint(DateTimeOffset At, double Mgdl);

/// <summary>Where the ranges of the glucose begin, in mg/dL.</summary>
public sealed record GlucoseLimits(double VeryLow, double Low, double High, double VeryHigh);

/// <summary>The glucose of the last hours, and where the site draws its limits.</summary>
/// <param name="Points">What was measured, the oldest first.</param>
/// <param name="Limits">The limits, or null when the site did not say.</param>
/// <param name="Mmol">Whether to show it in mmol/L.</param>
public sealed record GlucoseHistory(IReadOnlyList<GlucosePoint> Points, GlucoseLimits? Limits, bool Mmol);

/// <summary>A dot of the graph. Both places are from 0 to 1, from the left and from the top.</summary>
/// <param name="X">Its place from the left.</param>
/// <param name="Y">Its place from the top.</param>
/// <param name="Color">Its color.</param>
/// <param name="AfterGap">Whether measurements are missing before it, so no line goes to it.</param>
public readonly record struct GraphDot(double X, double Y, Rgb Color, bool AfterGap);

/// <summary>A line across the graph, with its place from the top, from 0 to 1.</summary>
public readonly record struct GraphLine(double Y, string Label);

/// <summary>The glucose of the last hours as places in a rectangle.</summary>
public sealed record GlucoseGraph(IReadOnlyList<GraphDot> Dots, GraphLine? Low, GraphLine? High)
{
    /// <summary>How many hours it goes back.</summary>
    public const int Hours = 6;

    /// <summary>The bottom of the graph, a little under what a sensor can measure.</summary>
    private const double Lowest = 36;

    /// <summary>The top of the graph, unless a glucose is above it: a scale that always fits would make every day look alike.</summary>
    private const double UsuallyHighest = 270;

    private double Highest { get; init; } = UsuallyHighest;

    public static GlucoseGraph Of(GlucoseHistory history, DateTimeOffset now, Theme theme)
    {
        var start = now.AddHours(-Hours);
        var points = history.Points.Where(p => p.At >= start).ToList();
        var gaps = Gaps(points);
        var highest = points.Select(p => p.Mgdl).Append(UsuallyHighest).Max();
        double Top(double mgdl) => TopOf(mgdl, highest);
        GraphLine? Line(double? mgdl) => mgdl is { } limit ? new GraphLine(Top(limit), Glucose.Number(limit, history.Mmol)) : null;
        return new GlucoseGraph(
            [.. points.Select((p, i) => new GraphDot(
                Math.Min(1, (p.At - start).TotalHours / Hours), Top(p.Mgdl), theme.Of(p.Mgdl, history.Limits).Rgb, gaps[i]))],
            Line(history.Limits?.Low), Line(history.Limits?.High))
        { Highest = highest };
    }

    /// <summary>The place of a glucose from the top, from 0 to 1.</summary>
    public double Top(double mgdl) => TopOf(mgdl, Highest);

    private static double TopOf(double mgdl, double highest) => 1 - Math.Max(0, Math.Min(1, (mgdl - Lowest) / (highest - Lowest)));

    /// <summary>
    /// Before which points measurements are missing, by the rule of the site (GlucoseGaps there): the time since the
    /// one before is more than three times what is usual around it.
    /// </summary>
    private static bool[] Gaps(IReadOnlyList<GlucosePoint> points)
    {
        const int Around = 4;
        var minutes = points.Skip(1).Select((p, i) => (p.At - points[i].At).TotalMinutes).ToList();
        var gaps = new bool[points.Count];
        for (var i = 0; i < minutes.Count; i++)
        {
            var near = minutes
                .Where((m, at) => at != i && Math.Abs(at - i) <= Around && m is >= 0.75 and <= 17).OrderBy(m => m).ToList();
            var usual = near.Count == 0 ? 5 : Math.Min(15, (near[(near.Count - 1) / 2] + near[near.Count / 2]) / 2);
            gaps[i + 1] = minutes[i] > usual * 3;
        }

        return gaps;
    }
}
