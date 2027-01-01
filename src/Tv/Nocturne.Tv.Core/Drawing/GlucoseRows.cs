using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>
/// Where the row of each person is, under each other. Of three or four people the one who needs help first has a
/// higher row. Their order never changes: people find each other by place.
/// </summary>
public sealed class GlucoseRows
{
    private const int Between = 16;
    private const int Bottom = 1008;

    /// <summary>The top of the first row when nothing is above it, which the heights below are for.</summary>
    public const int Top = 24;

    /// <summary>How long a row stays high after the glucose is back, which at a limit goes back and forth.</summary>
    private static readonly TimeSpan StaysHigh = TimeSpan.FromMinutes(10);

    private static readonly GlucoseField[] MostUrgentFirst = [GlucoseField.VeryLow, GlucoseField.Low, GlucoseField.VeryHigh];

    private Guid? _high;
    private DateTimeOffset _until;

    /// <param name="people">Everybody, in their order, with what their field stands for.</param>
    /// <param name="top">Where the first row begins.</param>
    /// <param name="now">The time.</param>
    public IReadOnlyList<(int Top, int Height)> Of(IReadOnlyList<(Guid Person, GlucoseField Field)> people, int top, DateTimeOffset now)
    {
        var high = HighOf(people, now);
        var (same, others, highest) = people.Count switch
        {
            <= 2 => (484, 484, 484),
            3 => (317, 272, 408),
            _ => (234, 208, 312),
        };
        var gaps = Between * (people.Count - 1);
        int Fitted(int height) => height * (Bottom - top - gaps) / (Bottom - Top - gaps);
        (same, others, highest) = (Fitted(same), Fitted(others), Fitted(highest));
        var rows = new List<(int Top, int Height)>();
        var y = top;
        foreach (var (person, _) in people)
        {
            var height = high is null ? same : person == high ? highest : others;
            rows.Add((y, height));
            y += height + Between;
        }

        return rows;
    }

    private Guid? HighOf(IReadOnlyList<(Guid Person, GlucoseField Field)> people, DateTimeOffset now)
    {
        foreach (var field in MostUrgentFirst)
        {
            var those = people.Where(p => p.Field == field).ToList();
            if (those.Count == 0)
                continue;
            // Of several who are alike, none is the one to look at first.
            (_high, _until) = (those.Count == 1 ? those[0].Person : null, now + StaysHigh);
            return _high;
        }

        if (now >= _until || people.All(p => p.Person != _high))
            _high = null;
        return _high;
    }
}
