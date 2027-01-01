namespace Nocturne.Tv.Core.Setup;

/// <summary>Tells a glucose that just came in from one that was there before, so that only the first moves on the screen.</summary>
public sealed class Arrivals
{
    /// <summary>
    /// The time of one glucose differs a little between two reads, as it is worked out from how long ago the site says it
    /// was. Sensors measure once a minute or less often.
    /// </summary>
    private static readonly TimeSpan Same = TimeSpan.FromSeconds(20);

    /// <summary>After a longer time without one the graph is another one, and nothing in it moved.</summary>
    private static readonly TimeSpan Follows = TimeSpan.FromMinutes(20);

    private IReadOnlyList<(Guid Person, DateTimeOffset? At)> _last = [];

    /// <summary>The places in <paramref name="people"/> of those with a new glucose. None when others were there the last time.</summary>
    public IReadOnlyList<int> Of(IReadOnlyList<ShownPerson> people)
    {
        var (last, now) = (_last, people.Select(p => (p.Person, NewestOf(p))).ToList());
        _last = now;
        if (!last.Select(p => p.Person).SequenceEqual(people.Select(p => p.Person)))
            return [];
        return [.. Enumerable.Range(0, now.Count).Where(i => now[i].Item2 - last[i].At is { } later && later > Same && later <= Follows)];
    }

    /// <summary>Counts what comes next as having been there, for when nobody saw what was before it.</summary>
    public void Forget() => _last = [];

    private static DateTimeOffset? NewestOf(ShownPerson person) =>
        person.Panel.History is { Points: { Count: > 0 } points } ? points[points.Count - 1].At : null;
}
