using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>A record of a V2 basal feed with the time it ran.</summary>
/// <param name="Raw">The start as Glooko sent it, which the ids hold.</param>
/// <param name="Again">Whether <paramref name="Raw"/> is the second showing of a time at whose first showing another span of the feed starts.</param>
internal sealed record GlookoV2Span<T>(T Record, DateTime Raw, DateTime Start, DateTime? End, bool Again);

/// <summary>
///     Reads the times of a V2 basal feed. Glooko sends the pump's wall clock with no zone, so when the clocks go back
///     one hour comes twice.
/// </summary>
/// <remarks>
///     A time that came twice is read at its first showing, unless the record has the offset of the second one, or the
///     span would then run beside another of its feed. A pump runs one span of a feed at a time, so one of the two ran an
///     hour later. Which one is known only from the offset or from an earlier start; two that start at the same time keep
///     the order Glooko sent. The first showing keeps the id without a mark, since stored spans have it, and so does a
///     second showing that is alone in its batch.
/// </remarks>
internal sealed class GlookoV2Spans(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    /// <returns>The spans in the order Glooko sent them, and how many records could not be read.</returns>
    public (IReadOnlyList<GlookoV2Span<T>> Spans, int Skipped) Read<T>(T?[]? records, string recordType)
        where T : class, IGlookoV2Span
    {
        if (records is null)
            return ([], 0);

        var timed = new List<(T Record, DateTime Raw)>();
        foreach (var record in ConnectorFaults.NonNullRecords(records, logger, connectorSource, recordType))
        {
            if (DateTime.TryParse(record.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var raw))
                timed.Add((record, raw));
            else
                logger.LogWarning(
                    "[{ConnectorSource}] Skipping {RecordType} with a timestamp that cannot be read: '{Timestamp}'",
                    connectorSource, recordType, record.Timestamp);
        }

        return (Place(timed), records.Length - timed.Count);
    }

    private List<GlookoV2Span<T>> Place<T>(List<(T Record, DateTime Raw)> timed) where T : class, IGlookoV2Span
    {
        var starts = timed.Select(span => timeMapper.GetCorrectedGlookoTime(span.Raw)).ToArray();
        var second = timed.Select(span => timeMapper.SecondShowing(span.Raw)).ToArray();
        var repeated = Enumerable.Range(0, timed.Count).Where(i => second[i] is not null).ToList();
        if (repeated.Count > 0)
        {
            var known = repeated.ToLookup(i => OffsetOf(timed[i].Record) is { } offset
                && (offset == timed[i].Raw - starts[i] || offset == timed[i].Raw - second[i]));
            var days = repeated.Select(i => timed[i].Raw.Date).ToHashSet();
            days.UnionWith([.. days.Select(day => day.AddDays(-1))]);
            var placed = Enumerable.Range(0, timed.Count).Where(i => days.Contains(timed[i].Raw.Date))
                .Except(known[false]).ToList();
            foreach (var i in known[true].Where(i => OffsetOf(timed[i].Record) == timed[i].Raw - second[i]))
                starts[i] = second[i]!.Value;

            foreach (var i in known[false].OrderBy(i => timed[i].Raw))
            {
                if (RunsBesideAnother(starts[i]) && !RunsBesideAnother(second[i]!.Value))
                    starts[i] = second[i]!.Value;
                placed.Add(i);

                bool RunsBesideAnother(DateTime start) => placed.Any(other =>
                    Overlap(start, Length(i), starts[other], Length(other)) > Math.Min(Length(i), Length(other)) / 2);
            }
        }

        var firstShowings = repeated.Where(i => starts[i] != second[i]).Select(i => timed[i].Raw).ToHashSet();
        return
        [
            .. timed.Select((span, i) => new GlookoV2Span<T>(
                span.Record, span.Raw, starts[i], Length(i) > 0 ? starts[i].AddSeconds(Length(i)) : null,
                Again: starts[i] == second[i] && firstShowings.Contains(span.Raw))),
        ];

        double Length(int i) => timed[i].Record.Duration;
    }

    /// <summary>For how many seconds two spans run at the same time; 0 or less when they do not.</summary>
    private static double Overlap(DateTime start, double seconds, DateTime otherStart, double otherSeconds) =>
        Math.Min((start - otherStart).TotalSeconds + seconds, otherSeconds) - Math.Max((start - otherStart).TotalSeconds, 0);

    private static TimeSpan? OffsetOf(IGlookoV2Span span)
    {
        var text = span.PumpTimestampUtcOffset;
        return TimeSpan.TryParseExact(
            text?.TrimStart('+', '-'), [@"hh\:mm", "hhmm"], CultureInfo.InvariantCulture, out var size)
            ? text!.StartsWith('-') ? -size : size
            : null;
    }
}
