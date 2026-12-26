using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>A record of a V2 basal feed with the time it ran.</summary>
/// <param name="Raw">The time as Glooko sent it that the ids hold (<see cref="GlookoTimeMapper.BasalTimes"/>).</param>
/// <param name="Again">Whether another span of the feed holds <paramref name="Raw"/> too and starts earlier, in an hour that came twice by either clock.</param>
/// <param name="GeneralStart">
///     The start by <paramref name="Raw"/>, where a span stored before the pump's clock was read is, or null when the
///     pump's clock shows no other time. Null too where the stored span can be another one: for a time that came twice
///     and is in the batch once, since a feed read to its last page can lack the other one, and for an id that two spans with different starts have.
/// </param>
internal sealed record GlookoV2Span<T>(T Record, DateTime Raw, DateTime Start, DateTime? End, bool Again, DateTime? GeneralStart);

/// <summary>What a V2 basal feed holds.</summary>
/// <param name="Spans">The live records, in the order Glooko sent them.</param>
/// <param name="Deleted">
///     The raw starts of the records Glooko deleted that no live record of the batch starts at. One of an hour that came
///     twice is left out: its id can be that of the basal of the other hour.
/// </param>
/// <param name="Replaced">As <paramref name="Deleted"/>, but those a live record of the batch does start at.</param>
/// <param name="Skipped">How many live records could not be read.</param>
/// <param name="Times">
///     Each live record with no time that can be read, as unread, and each other record that has a guid, as read: only a
///     guid tells that a later record is the same one with its time corrected.
/// </param>
internal sealed record GlookoV2SpanFeed<T>(IReadOnlyList<GlookoV2Span<T>> Spans, IReadOnlyList<DateTime> Deleted, IReadOnlyList<DateTime> Replaced, int Skipped, IReadOnlyList<FeedRecord> Times);

/// <summary>
///     Reads the times of a V2 basal feed. Glooko sends the pump's wall clock with no zone, so when the clocks go back
///     one hour comes twice.
/// </summary>
/// <remarks>
///     A time that came twice is read at its first showing, unless the record has the offset of the second one, or an
///     earlier record of the batch starts at the same time: of two that start together, the later one in the order Glooko
///     sent ran an hour later. Spans that only overlap are left as they are, since nothing shows that a length is the
///     time that ran and not the time programmed. A record with no length shows nothing either, since Glooko sends such
///     ones beside a real basal at its start. The first showing keeps the id without a mark, since stored spans have
///     it, and so does a second showing that is alone in its batch.
/// </remarks>
internal sealed class GlookoV2Spans(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    /// <summary>
    ///     The earliest time of <paramref name="records"/> that a batch of changed records alone does not settle: that of a
    ///     deleted record, whose id a live one may have, and the earlier one of a record with a time that came twice. Null
    ///     when there is none.
    /// </summary>
    public DateTime? UnsettledFrom<T>(IEnumerable<T?> records) where T : class, IGlookoV2Span =>
        records.Where(record => record is not null).Min(record => TimesOf(record!) switch
        {
            null => (DateTime?)null,
            var (raw, _) when record!.SoftDeleted == true => raw,
            var (raw, clock) when CameTwice(raw, clock) =>
                raw < clock ? raw : clock,
            _ => null,
        });

    private static (DateTime Id, DateTime Start)? TimesOf(IGlookoV2Span record) =>
        GlookoTimeMapper.BasalTimes(record.Timestamp, record.PumpTimestamp);

    /// <summary>Whether two basals can have the id of <paramref name="raw"/>: that time came twice, or the pump's did.</summary>
    private bool CameTwice(DateTime raw, DateTime clock) =>
        timeMapper.SecondShowingInZone(raw) is not null || timeMapper.SecondShowing(clock) is not null;

    public GlookoV2SpanFeed<T> Read<T>(T?[]? records, string recordType)
        where T : class, IGlookoV2Span
    {
        if (records is null)
            return new GlookoV2SpanFeed<T>([], [], [], 0, []);

        var timed = new List<(T Record, DateTime Raw, DateTime Clock)>();
        var deleted = new HashSet<DateTime>();
        var times = new List<FeedRecord>();
        var skipped = records.Count(record => record is null);
        foreach (var record in LastOfEach(ConnectorFaults.NonNullRecords(records, logger, connectorSource, recordType)))
        {
            var isTimed = TimesOf(record) is not null;
            if (!string.IsNullOrEmpty(record.Guid))
                times.Add(new FeedRecord(UnreadRecord.KeyOf(recordType, record.Guid), At: null, IsUnread: !isTimed && record.SoftDeleted != true));
            else if (!isTimed && record.SoftDeleted != true)
                times.Add(new FeedRecord(UnreadRecord.KeyOf(recordType, UnreadRecord.DigestOf(record.Timestamp ?? "")), At: null, IsUnread: true));

            if (record.SoftDeleted == true)
            {
                if (TimesOf(record) is var (gone, goneClock) && !CameTwice(gone, goneClock))
                    deleted.Add(gone);
                continue;
            }

            if (TimesOf(record) is var (raw, clock))
            {
                timed.Add((record, raw, clock));
                continue;
            }

            skipped++;
            logger.LogWarning(
                "[{ConnectorSource}] Skipping {RecordType} with a timestamp that cannot be read: '{Timestamp}'",
                connectorSource, recordType, record.Timestamp);
        }

        var replaced = deleted.Intersect(timed.Select(span => span.Raw)).ToList();
        return new GlookoV2SpanFeed<T>(Place(timed), [.. deleted.Except(replaced)], replaced, skipped, times);
    }

    private List<GlookoV2Span<T>> Place<T>(List<(T Record, DateTime Raw, DateTime Clock)> timed) where T : class, IGlookoV2Span
    {
        var starts = timed.Select(span => timeMapper.GetCorrectedGlookoTime(span.Clock)).ToArray();
        var second = timed.Select(span => timeMapper.SecondShowing(span.Clock)).ToArray();
        var repeated = Enumerable.Range(0, timed.Count).Where(i => second[i] is not null).ToList();
        var known = repeated.Where(i => OffsetOf(timed[i].Record) is { } offset
            && (offset == timed[i].Clock - starts[i] || offset == timed[i].Clock - second[i])).ToHashSet();
        foreach (var i in known.Where(i => OffsetOf(timed[i].Record) == timed[i].Clock - second[i]))
            starts[i] = second[i]!.Value;

        var taken = known.Select(i => starts[i]).ToHashSet();
        foreach (var i in repeated.Where(i => !known.Contains(i) && Length(i) > 0))
        {
            if (!taken.Add(starts[i]) && taken.Add(second[i]!.Value))
                starts[i] = second[i]!.Value;
        }

        var sharedRaws = Enumerable.Range(0, timed.Count).ToLookup(i => timed[i].Raw, i => starts[i]);
        var again = timed.Select((span, i) => CameTwice(span.Raw, span.Clock) && starts[i] > sharedRaws[span.Raw].Min()).ToArray();
        var startsById = Enumerable.Range(0, timed.Count).ToLookup(i => (timed[i].Raw, again[i]), i => starts[i]);
        return
        [
            .. timed.Select((span, i) => new GlookoV2Span<T>(
                span.Record, span.Raw, starts[i], Length(i) > 0 ? starts[i].AddSeconds(Length(i)) : null, again[i], GeneralStart(i))),
        ];

        DateTime? GeneralStart(int i)
        {
            var (_, raw, clock) = timed[i];
            var hourKnown = !CameTwice(raw, clock) || sharedRaws[raw].Distinct().Count() > 1;
            if (raw == clock || !hourKnown || startsById[(raw, again[i])].Distinct().Count() > 1)
                return null;

            return (again[i] ? timeMapper.SecondShowingInZone(raw) : null) ?? timeMapper.GetCorrectedGlookoTime(raw);
        }

        int Length(int i) => timed[i].Record.Duration ?? 0;
    }

    /// <summary>A record that changed while the feed was read is on two pages, and the last one holds.</summary>
    private static IEnumerable<T> LastOfEach<T>(IReadOnlyList<T> records) where T : class, IGlookoV2Span
    {
        var last = records.Where(record => !string.IsNullOrEmpty(record.Guid))
            .GroupBy(record => record.Guid).ToDictionary(same => same.Key!, same => same.Last());
        return records.Where(record => string.IsNullOrEmpty(record.Guid) || ReferenceEquals(last[record.Guid], record));
    }

    private static TimeSpan? OffsetOf(IGlookoV2Span span)
    {
        var text = span.PumpTimestampUtcOffset;
        return TimeSpan.TryParseExact(
            text?.TrimStart('+', '-'), [@"hh\:mm", "hhmm"], CultureInfo.InvariantCulture, out var size)
            ? text!.StartsWith('-') ? -size : size
            : null;
    }
}
