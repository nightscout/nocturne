using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>A record of a V2 basal feed with the time it ran.</summary>
/// <param name="Raw">The time the ids hold (<see cref="GlookoTimeMapper.BasalTimes"/>), as Glooko sent it.</param>
/// <param name="Again">Whether the span starts at the second showing of a time at whose first showing another span with the same <paramref name="Raw"/> starts.</param>
/// <param name="GeneralStart">
///     The start by <paramref name="Raw"/>, when the pump's clock shows another time. Null too for a second showing that
///     is alone in a feed not read in full: its id is without a mark, so the stored row can be that of the first one.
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
internal sealed record GlookoV2SpanFeed<T>(IReadOnlyList<GlookoV2Span<T>> Spans, IReadOnlyList<DateTime> Deleted, IReadOnlyList<DateTime> Replaced, int Skipped);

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
    ///     The earliest raw start of <paramref name="records"/> that a batch of changed records alone does not settle: that
    ///     of a deleted record, whose time a live one may have, and that of a time that came twice. Null when there is none.
    /// </summary>
    public DateTime? UnsettledFrom<T>(IEnumerable<T?> records) where T : class, IGlookoV2Span =>
        records.Where(record => record is not null)
            .Select(record => (record!.SoftDeleted, Times: TimesOf(record)))
            .Where(record => record.Times is { } times && (record.SoftDeleted == true || timeMapper.SecondShowing(times.Start) is not null))
            .Min(record => record.Times?.Id);

    private static (DateTime Id, DateTime Start)? TimesOf(IGlookoV2Span record) =>
        GlookoTimeMapper.BasalTimes(record.Timestamp, record.PumpTimestamp);

    /// <param name="records">The records of the feed.</param>
    /// <param name="recordType">What the log calls one.</param>
    /// <param name="readInFull">Whether the feed was read to its last record, so a span that shares an id is among them.</param>
    public GlookoV2SpanFeed<T> Read<T>(T?[]? records, string recordType, bool readInFull = false)
        where T : class, IGlookoV2Span
    {
        if (records is null)
            return new GlookoV2SpanFeed<T>([], [], [], 0);

        var timed = new List<(T Record, DateTime Raw, DateTime Clock)>();
        var deleted = new HashSet<DateTime>();
        var skipped = records.Count(record => record is null);
        foreach (var record in LastOfEach(ConnectorFaults.NonNullRecords(records, logger, connectorSource, recordType)))
        {
            var times = TimesOf(record);
            if (record.SoftDeleted == true)
            {
                if (times is { } gone && timeMapper.SecondShowing(gone.Start) is null)
                    deleted.Add(gone.Id);
                continue;
            }

            if (times is { } live)
            {
                timed.Add((record, live.Id, live.Start));
                continue;
            }

            skipped++;
            logger.LogWarning(
                "[{ConnectorSource}] Skipping {RecordType} with a timestamp that cannot be read: '{Timestamp}'",
                connectorSource, recordType, record.Timestamp);
        }

        var replaced = deleted.Intersect(timed.Select(span => span.Raw)).ToList();
        return new GlookoV2SpanFeed<T>(Place(timed, readInFull), [.. deleted.Except(replaced)], replaced, skipped);
    }

    private List<GlookoV2Span<T>> Place<T>(List<(T Record, DateTime Raw, DateTime Clock)> timed, bool readInFull) where T : class, IGlookoV2Span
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

        var firstShowings = repeated.Where(i => starts[i] != second[i]).Select(i => timed[i].Raw).ToHashSet();
        return
        [
            .. timed.Select((span, i) => new GlookoV2Span<T>(
                span.Record, span.Raw, starts[i], Length(i) > 0 ? starts[i].AddSeconds(Length(i)) : null,
                IsAgain(i), GeneralStart(i))),
        ];

        bool IsAgain(int i) => starts[i] == second[i] && firstShowings.Contains(timed[i].Raw);

        DateTime? GeneralStart(int i)
        {
            var (_, raw, clock) = timed[i];
            if (raw == clock || (starts[i] == second[i] && !IsAgain(i) && !readInFull))
                return null;
            return (IsAgain(i) ? timeMapper.SecondShowing(raw) : null) ?? timeMapper.GetCorrectedGlookoTime(raw);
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
