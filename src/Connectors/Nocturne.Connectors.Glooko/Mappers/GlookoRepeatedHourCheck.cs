using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Counts what an answer shows about the hour that comes twice when summer time ends. Without a captured answer of
///     such a night, nothing says how to find the records of the second showing, and only basals that share a start are
///     placed there (<see cref="GlookoRepeatedHour"/>). The log holds the counts and never a time.
/// </summary>
/// <remarks>
///     A dense feed in the order of the events has one large step against its direction, and one sorted by the clock has
///     none. Two devices that upload the same hour one after the other look like the first, but then the hour before holds
///     as many records as the repeated one, and not half. An upload before the hour came again proves the first showing. A
///     second clock in the record that does not change with summer time is an hour further from the first in the second
///     showing.
/// </remarks>
internal sealed class GlookoRepeatedHourCheck(GlookoTimeMapper timeMapper)
{
    /// <summary>How many distances of the other time the log names, the most frequent ones.</summary>
    private const int MostDistances = 3;

    private static int Largest(IEnumerable<TimeSpan> steps) =>
        Math.Max(0, (int)Math.Round(steps.DefaultIfEmpty().Max().TotalMinutes));

    private readonly SortedDictionary<(string Field, DateTime Night), Tally> _nights = [];

    private sealed record Tally(
        int Records, int HourBefore, int Shared, int Forward, int Same, int Back, int LargestForward, int LargestBack,
        int UploadedBefore, int Stamped, string OtherAhead);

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
        var hourBefore = new Dictionary<DateTime, int>();
        foreach (var record in records ?? [])
        {
            if (record is null || Read(record, clockOf) is not var (clock, second, isRepeated))
                continue;

            if (!isRepeated)
                hourBefore[second.Date] = hourBefore.GetValueOrDefault(second.Date) + 1;
            else
                repeated.Add((clock, second, GlookoTimeMapper.ParseUtc(uploadedOf?.Invoke(record)), GlookoTimeMapper.ParseUtc(otherOf?.Invoke(record))));
        }

        foreach (var night in repeated.GroupBy(record => record.Second.Date))
        {
            var sent = night.ToList();
            if (_nights.TryGetValue((field, night.Key), out var held) && held.Records >= sent.Count)
                continue;

            var steps = sent.Zip(sent.Skip(1), (one, next) => next.Clock - one.Clock).ToList();
            var ahead = sent.Where(record => record.Other is not null)
                .GroupBy(record => (int)Math.Round((record.Other!.Value - record.Clock).TotalMinutes))
                .OrderByDescending(same => same.Count()).ThenBy(same => same.Key).Take(MostDistances)
                .Select(same => $"{same.Key} minutes in {same.Count()}").ToList();
            _nights[(field, night.Key)] = new Tally(
                sent.Count, hourBefore.GetValueOrDefault(night.Key),
                sent.GroupBy(record => record.Clock).Where(same => same.Count() > 1).Sum(same => same.Count()),
                steps.Count(step => step > TimeSpan.Zero), steps.Count(step => step == TimeSpan.Zero), steps.Count(step => step < TimeSpan.Zero),
                Largest(steps), Largest(steps.Select(step => -step)),
                sent.Count(record => record.Uploaded < record.Second), sent.Count(record => record.Uploaded is not null),
                ahead.Count == 0 ? "unknown" : string.Join(", ", ahead));
        }
    }

    /// <summary>
    ///     The time of a record in the repeated hour with its second showing, or of one in the hour before with that of the
    ///     time an hour later. Null for any other, and for one that cannot be read: a check costs no sync.
    /// </summary>
    private (DateTime Clock, DateTime Second, bool IsRepeated)? Read<T>(T record, Func<T, DateTime?> clockOf)
    {
        try
        {
            if (clockOf(record) is not { } clock)
                return null;

            return timeMapper.SecondShowing(clock) is { } second ? (clock, second, true)
                : timeMapper.SecondShowing(clock.AddHours(1)) is { } next ? (clock, next, false) : null;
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
                "[{ConnectorSource}] Repeated hour in the Glooko {Field}: {Records} records, {HourBefore} in the hour before, "
                + "{Shared} share their time with another. In the order sent, {Forward} steps go forward by up to {LargestForward} "
                + "minutes, {Same} stay and {Back} go back by up to {LargestBack} minutes. {UploadedBefore} of {Stamped} with an "
                + "upload time were uploaded before the hour came again. Other time of the record ahead by: {OtherAhead}",
                connectorSource, field, tally.Records, tally.HourBefore, tally.Shared, tally.Forward, tally.LargestForward,
                tally.Same, tally.Back, tally.LargestBack, tally.UploadedBefore, tally.Stamped, tally.OtherAhead);
    }
}
