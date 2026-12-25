namespace Nocturne.Core.Contracts.Health;

/// <summary>
/// When the records of each source are hidden because another source owns the day (<see cref="HealthSourceOrder"/>).
/// </summary>
public sealed record HiddenSourceSpans(IReadOnlyList<HiddenSourceSpans.Hidden> Sources)
{
    /// <summary>Hides nothing.</summary>
    public static readonly HiddenSourceSpans None = new([]);

    /// <summary>The spans <c>[Starts[i], Ends[i])</c> of one source, ascending and apart.</summary>
    /// <param name="DataSource">The <see cref="HealthSourceName"/>, or null for the records that name none.</param>
    /// <param name="Starts">The UTC instants the spans start at.</param>
    /// <param name="Ends">The UTC instants the spans end at.</param>
    public sealed record Hidden(string? DataSource, DateTime[] Starts, DateTime[] Ends);

    /// <summary>The spans of the days in which a source sent records and another one owns the day.</summary>
    /// <param name="starts">The start of each day, and the end of the last.</param>
    /// <param name="sent">Which source sent records on which day. A day on which none can own hides nothing.</param>
    /// <param name="order">Which source owns a day.</param>
    public static HiddenSourceSpans Of(
        IReadOnlyList<DateTime> starts, IEnumerable<HealthSourceDay> sent, HealthSourceOrder order)
    {
        var hidden = new List<(string? Source, int Day)>();
        foreach (var day in sent.GroupBy(d => d.Day))
        {
            // Order, not Min: Min passes over null, which is the source of the records that name none.
            var candidates = day.Where(d => d.CanOwn).Select(d => d.DataSource).Order(order).ToList();
            if (candidates.Count == 0)
                continue;

            var owner = candidates[0];
            hidden.AddRange(day.Where(d => d.DataSource != owner).Select(d => (d.DataSource, day.Key)));
        }

        return new([.. hidden.GroupBy(h => h.Source).Select(source =>
        {
            var (from, to) = (new List<DateTime>(), new List<DateTime>());
            foreach (var day in source.Select(h => h.Day).Order())
            {
                if (to.Count > 0 && to[^1] == starts[day])
                {
                    to[^1] = starts[day + 1];
                    continue;
                }

                from.Add(starts[day]);
                to.Add(starts[day + 1]);
            }

            return new Hidden(source.Key, [.. from], [.. to]);
        })]);
    }
}
