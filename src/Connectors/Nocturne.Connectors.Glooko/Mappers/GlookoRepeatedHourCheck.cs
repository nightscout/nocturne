using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Counts what an answer shows about the hour that comes twice when summer time ends, for the feeds whose records are
///     all read at its first showing. No captured answer of such a night exists, so nothing says yet which record belongs
///     to the second one. The log holds the counts and never a time.
/// </summary>
/// <remarks>
///     A dense feed that Glooko sends in the order of the events goes back once, by an hour, and one sorted by the clock
///     never does. An upload before the hour came again proves the first showing. A second clock in the record
///     that does not change with summer time is an hour further from the first in the second showing.
/// </remarks>
internal sealed class GlookoRepeatedHourCheck(GlookoTimeMapper timeMapper)
{
    private readonly SortedDictionary<(string Field, DateTime Night), Tally> _nights = [];

    private sealed record Tally(
        int Records, int Shared, int Forward, int Same, int Back, int UploadedBefore, int Stamped, string OtherAhead);

    public void Clear() => _nights.Clear();

    /// <param name="field">The name the log gives the feed.</param>
    /// <param name="records">
    ///     The records of one answer, in the order Glooko sent them. Of the answers that hold the same night, the one with
    ///     the most records of it counts, since windows overlap and a night is read again.
    /// </param>
    /// <param name="clockOf">The time of a record as the clock showed it, or null to leave the record out.</param>
    /// <param name="uploadedOf">When it was uploaded, in real UTC.</param>
    /// <param name="otherOf">Another time of the record, which may be on another clock.</param>
    public void Add<T>(
        string field, IEnumerable<T?>? records, Func<T, DateTime?> clockOf,
        Func<T, string?>? uploadedOf = null, Func<T, string?>? otherOf = null)
        where T : class
    {
        var repeated = new List<(DateTime Clock, DateTime Second, DateTime? Uploaded, DateTime? Other)>();
        foreach (var record in records ?? [])
        {
            if (record is not null && Showings(record, clockOf) is var (clock, second))
                repeated.Add((clock, second, GlookoTimeMapper.ParseUtc(uploadedOf?.Invoke(record)), GlookoTimeMapper.ParseUtc(otherOf?.Invoke(record))));
        }

        foreach (var night in repeated.GroupBy(record => record.Second.Date))
        {
            var sent = night.ToList();
            if (_nights.TryGetValue((field, night.Key), out var held) && held.Records >= sent.Count)
                continue;

            var steps = sent.Zip(sent.Skip(1), (one, next) => next.Clock.CompareTo(one.Clock)).ToList();
            var ahead = sent.Where(record => record.Other is not null)
                .Select(record => (int)Math.Round((record.Other!.Value - record.Clock).TotalMinutes)).ToList();
            _nights[(field, night.Key)] = new Tally(
                sent.Count,
                sent.GroupBy(record => record.Clock).Where(same => same.Count() > 1).Sum(same => same.Count()),
                steps.Count(step => step > 0), steps.Count(step => step == 0), steps.Count(step => step < 0),
                sent.Count(record => record.Uploaded < record.Second), sent.Count(record => record.Uploaded is not null),
                ahead.Count == 0 ? "unknown" : $"{ahead.Min()} to {ahead.Max()} minutes");
        }
    }

    /// <summary>The time of a record and its second showing, or null when it came once or cannot be read: a check costs no sync.</summary>
    private (DateTime Clock, DateTime Second)? Showings<T>(T record, Func<T, DateTime?> clockOf)
    {
        try
        {
            return clockOf(record) is { } clock && timeMapper.SecondShowing(clock) is { } second ? (clock, second) : null;
        }
        catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
        {
            return null;
        }
    }

    public void Log(ILogger logger, string connectorSource)
    {
        foreach (var ((field, _), tally) in _nights)
            logger.LogInformation(
                "[{ConnectorSource}] Repeated hour in the Glooko {Field}: {Records} records, {Shared} share their time with "
                + "another. In the order sent, {Forward} steps go forward, {Same} stay and {Back} go back. {UploadedBefore} of "
                + "{Stamped} with an upload time were uploaded before the hour came again. Other time of the record ahead by: {OtherAhead}",
                connectorSource, field, tally.Records, tally.Shared, tally.Forward, tally.Same, tally.Back,
                tally.UploadedBefore, tally.Stamped, tally.OtherAhead);
    }
}
