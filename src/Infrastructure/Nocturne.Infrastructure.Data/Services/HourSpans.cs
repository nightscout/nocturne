namespace Nocturne.Infrastructure.Data.Services;

/// <summary>The time around the hours a sweep has to look at again, with consecutive hours joined.</summary>
internal static class HourSpans
{
    /// <param name="orderedHours">The starts of the hours, ascending.</param>
    /// <param name="before">How much of the time before a run of hours belongs to it.</param>
    /// <param name="after">How much of the time after a run of hours belongs to it.</param>
    public static IEnumerable<(DateTime From, DateTime To)> Of(
        IEnumerable<DateTime> orderedHours, TimeSpan before, TimeSpan after)
    {
        var hour = TimeSpan.FromHours(1);
        (DateTime First, DateTime Last)? run = null;
        foreach (var h in orderedHours)
        {
            if (run is { } r && h - r.Last <= hour)
            {
                run = (r.First, h);
                continue;
            }

            if (run is { } done)
                yield return (done.First - before, done.Last + hour + after);
            run = (h, h);
        }

        if (run is { } last)
            yield return (last.First - before, last.Last + hour + after);
    }
}
