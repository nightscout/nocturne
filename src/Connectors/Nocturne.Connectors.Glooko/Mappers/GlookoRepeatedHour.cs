namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Reads the starts of the spans of one Glooko feed. Glooko sends the wall clock with no zone, so when the clocks go
///     back one hour comes twice.
/// </summary>
/// <remarks>
///     A time that came twice is read at its first showing, unless the record has the offset of the second one, or an
///     earlier record of the batch starts at the same time: of two that start together, the later one in the order Glooko
///     sent ran an hour later. Spans that only overlap are left as they are, since nothing shows that a length is the
///     time that ran and not the time programmed. A record with no length shows nothing either, since Glooko sends such
///     ones beside a real basal at its start. The first showing keeps the id without a mark, since stored spans have
///     it, and so does a second showing that is alone in its batch.
/// </remarks>
internal sealed class GlookoRepeatedHour(GlookoTimeMapper timeMapper)
{
    /// <summary>A record to place.</summary>
    /// <param name="Clock">The start as the clock showed it.</param>
    /// <param name="ShowsSpan">Whether the record is a span that ran, so that another one at its start ran in the other hour.</param>
    /// <param name="Offset">The offset of that clock from UTC, where the record has one.</param>
    public readonly record struct Reading(DateTime Clock, bool ShowsSpan, TimeSpan? Offset = null);

    /// <summary>The start of each of <paramref name="feed"/>, which are in the order Glooko sent them.</summary>
    public DateTime[] StartsOf(IReadOnlyList<Reading> feed)
    {
        var starts = feed.Select(reading => timeMapper.GetCorrectedGlookoTime(reading.Clock)).ToArray();
        var second = feed.Select(reading => timeMapper.SecondShowing(reading.Clock)).ToArray();
        var repeated = Enumerable.Range(0, feed.Count).Where(i => second[i] is not null).ToList();
        var known = repeated.Where(i => feed[i].Offset is { } offset
            && (offset == feed[i].Clock - starts[i] || offset == feed[i].Clock - second[i])).ToHashSet();
        foreach (var i in known.Where(i => feed[i].Offset == feed[i].Clock - second[i]))
            starts[i] = second[i]!.Value;

        var taken = known.Select(i => starts[i]).ToHashSet();
        foreach (var i in repeated.Where(i => !known.Contains(i) && feed[i].ShowsSpan))
        {
            if (!taken.Add(starts[i]) && taken.Add(second[i]!.Value))
                starts[i] = second[i]!.Value;
        }

        return starts;
    }
}
