using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Counts, for each field whose clock no captured payload has settled, whether its values fit local time or
///     UTC. Accounts outside UTC settle it over many records, so the log holds the counts and never a time.
/// </summary>
/// <remarks>
///     Glooko stamps a record in real UTC (<see cref="IGlookoStamped"/>) at or after its event. A reading that is
///     later than the first stamp is therefore wrong, and one shortly before it is likely right. A record uploaded
///     about as late as the zone is wide fits the wrong reading, so only the larger count says something.
/// </remarks>
public sealed class GlookoClockCheck(GlookoTimeMapper timeMapper)
{
    /// <summary>How far a clock may run ahead of Glooko's.</summary>
    private static readonly TimeSpan Drift = TimeSpan.FromMinutes(5);

    /// <summary>How soon after its event an upload counts as prompt. Below the narrowest offset from UTC in use.</summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromMinutes(20);

    private readonly SortedDictionary<string, Tally> _fields = new(StringComparer.Ordinal);

    private sealed class Tally
    {
        public int Local, Utc, Undecided, Neither, Unstamped;
    }

    public void Clear() => _fields.Clear();

    /// <param name="field">The name the log gives the field.</param>
    /// <param name="records">The records of one answer. A null one, or one whose time cannot be read, is left out.</param>
    /// <param name="timeOf">The field.</param>
    public void Add<T>(string field, IEnumerable<T?>? records, Func<T, string?> timeOf) where T : class, IGlookoStamped =>
        Add(field, records, timeOf, record => [record]);

    /// <inheritdoc cref="Add{T}(string, IEnumerable{T}, Func{T, string})"/>
    /// <param name="stampedOf">What carries the stamps of a record.</param>
    public void Add<T>(
        string field, IEnumerable<T?>? records, Func<T, string?> timeOf, Func<T, IEnumerable<IGlookoStamped>> stampedOf)
        where T : class
    {
        foreach (var record in records ?? [])
        {
            if (record is null || Parse(timeOf(record)) is not { } raw)
                continue;

            if (!_fields.TryGetValue(field, out var tally))
                _fields[field] = tally = new Tally();

            var stamps = stampedOf(record)
                .SelectMany(stamped => new[] { stamped.SyncTimestamp, stamped.UpdatedAt, stamped.CreatedAt })
                .Select(Parse).OfType<DateTime>().ToList();
            if (stamps.Count == 0)
                tally.Unstamped++;
            else
                Count(tally, raw, stamps.Min());
        }
    }

    public void Log(ILogger logger, string connectorSource)
    {
        foreach (var (field, tally) in _fields)
            logger.LogInformation(
                "[{ConnectorSource}] Clock of the Glooko {Field}: {Local} fit local time, {Utc} fit UTC, "
                + "{Undecided} fit both, {Neither} fit neither, {Unstamped} have no upload time",
                connectorSource, field, tally.Local, tally.Utc, tally.Undecided, tally.Neither, tally.Unstamped);
    }

    private void Count(Tally tally, DateTime raw, DateTime stamped)
    {
        var sinceLocal = stamped - timeMapper.GetCorrectedGlookoTime(raw);
        var sinceUtc = stamped - raw;
        var local = sinceLocal >= -Drift;
        var utc = sinceUtc >= -Drift;
        if (local && utc && (sinceLocal <= Prompt) != (sinceUtc <= Prompt))
            (local, utc) = (sinceLocal <= Prompt, sinceUtc <= Prompt);

        if (local && utc)
            tally.Undecided++;
        else if (local)
            tally.Local++;
        else if (utc)
            tally.Utc++;
        else
            tally.Neither++;
    }

    private static DateTime? Parse(string? time) =>
        DateTime.TryParse(
            time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
