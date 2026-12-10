namespace Nocturne.Connectors.Tandem.EventParser;

/// <summary>
/// Which records the pump's clock changes move: those it reads otherwise than the zone alone does, told
/// by each record's twin among the records the same events map to when read in the zone alone
/// (<see cref="TandemPumpClock.Of"/> with no events). A stored row whose time differs from such a record's
/// was stored before its clock change was read; one whose time differs only from the zone's was not.
/// </summary>
public static class TandemClockReads
{
    /// <summary>Whether the clock reads a record otherwise than the zone does. A record with no twin counts as the clock's.</summary>
    /// <param name="zoneRecords">The records the same events map to in the zone alone.</param>
    /// <param name="key">The id a record and its twin share.</param>
    /// <param name="times">The times a record is read at.</param>
    public static Func<T, bool> Of<T>(
        IEnumerable<T>? zoneRecords, Func<T, string?> key, Func<T, (DateTime Start, DateTime? End)> times)
    {
        var zone = (zoneRecords ?? [])
            .Where(record => key(record) is not null)
            .GroupBy(record => key(record)!)
            .ToDictionary(group => group.Key, group => times(group.Last()));
        return record => key(record) is not { } id || !zone.TryGetValue(id, out var read) || read != times(record);
    }
}
