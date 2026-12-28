using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>The spans a payload yields, and the one it holds no end for.</summary>
/// <param name="Spans">The spans, each closed by the delivery event that follows it.</param>
/// <param name="UnclosedFrom">
///     The start of the span the payload cannot close — the last event's, when nothing above it was
///     fetched — or <c>null</c> when every span has an end. That span is absent from
///     <paramref name="Spans"/>, because the records upsert on a stable id and any end invented for
///     it (the fetch's upper bound, or the pump's newest event) overwrites the real one already
///     stored, either shortening the span or stretching it over days it did not run.
/// </param>
/// <param name="Runs">
///     The run of the log each span is read from, by legacy id: a new one starts after every span of
///     <paramref name="EndUnknown"/>, and a stored span between two runs says nothing of what the source holds.
/// </param>
/// <param name="EndUnknown">
///     The legacy ids of the spans whose ending event lies in a gap of the read (<see cref="TandemReadGaps"/>). They
///     are published with no end: the pump delivered them, and a reader ends such a span at the next one.
/// </param>
/// <param name="Newest">
///     The legacy id of the span the end of the fetch closed, or <c>null</c> when none was. The event that ends it is
///     still to come, so a row stored for it keeps the end it has until a later read closes it.
/// </param>
/// <param name="OverDateSet">
///     The legacy ids of the spans with a set of the pump's date before the event that closes them. What the pump
///     logged between the two lies under other pump dates, so only a read of those dates too knows their end.
/// </param>
public readonly record struct TandemBasalSpans(
    List<TempBasal> Spans, DateTime? UnclosedFrom,
    IReadOnlyDictionary<string, int> Runs, IReadOnlySet<string> EndUnknown,
    string? Newest, IReadOnlySet<string> OverDateSet);

/// <summary>
/// Maps Tandem basal-delivery events (emitted roughly every five minutes) to <see cref="TempBasal"/>
/// spans. Each span runs from one delivery event to the next the pump logged, by its sequence rather
/// than its wall clock, which a set of the pump clock moves back; the final span ends at the point the
/// fetch is complete through. Mirrors <c>tconnectsync</c>'s <c>process_basal.py</c>,
/// including the <c>IGNORE_ZERO_UNIT_BASAL</c> behaviour, except that an event with no rate is a span of
/// unknown rate, not a zero one.
/// </summary>
public sealed class TandemBasalMapper(ILogger logger, TandemPumpClock clock, TandemPumpKey pump)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TandemConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TandemPumpClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    /// <param name="fetchedThroughUtc">
    ///     The point the payload is complete through, which closes the final span, or <c>null</c>
    ///     when the fetch stopped short of the pump's newest event and that span's successor was
    ///     never fetched — see <see cref="TandemBasalSpans.UnclosedFrom"/>.
    /// </param>
    /// <param name="gaps">Where the read lacks events.</param>
    /// <param name="events">The delivery events.</param>
    /// <param name="ignoreZeroUnitBasal">Whether a span of 0 U/h is left out.</param>
    public TandemBasalSpans Map(
        IEnumerable<TandemPumpEvent> events, DateTime? fetchedThroughUtc, bool ignoreZeroUnitBasal,
        TandemReadGaps? gaps = null)
    {
        var ordered = events
            .Select(ev => (Event: ev, At: _clock.Resolve(ev)))
            .OrderBy(x => (x.Event.SequenceGroup, x.Event.SeqNum))
            .ToList();

        var records = new List<TempBasal>();
        DateTime? unclosedFrom = null;
        var runs = new Dictionary<string, int>();
        var endUnknown = new HashSet<string>();
        string? newest = null;
        var overDateSet = new HashSet<string>();
        var nextRun = 0;

        for (var i = 0; i < ordered.Count; i++)
        {
            var (ev, (start, utcOffset)) = ordered[i];
            var next = i < ordered.Count - 1 ? ordered[i + 1].Event : null;
            var cut = gaps?.Follows(ev, next) == true;
            var run = cut ? nextRun++ : nextRun;

            double? rate = ReportedBasalRate.Known(ev.Num("Commanded Rate")) is { } milliunits and not NotSet
                ? TandemMapHelpers.MilliunitsToUnits(milliunits)
                : null;
            if (ignoreZeroUnitBasal && rate < 0.01)
                continue;

            DateTime? end = cut ? null : next is null ? fetchedThroughUtc : ordered[i + 1].At.Utc;
            if (end is null && !cut)
            {
                unclosedFrom = start;
                continue;
            }

            // It ran for no time, and stored with no end it would hide the span of the next event, which starts with it.
            if (rate is null && next is not null && end == start)
                continue;

            var legacyId = LegacyIdOf(pump, ev);
            runs[legacyId] = run;
            if (cut)
                endUnknown.Add(legacyId);
            else if (next is null)
                newest = legacyId;
            else if (SetsDateBetween(ev, next))
                overDateSet.Add(legacyId);
            records.Add(new TempBasal
            {
                StartTimestamp = start,
                EndTimestamp = end > start ? end : null,
                UtcOffset = utcOffset,
                Device = TandemMapHelpers.Source,
                LegacyId = legacyId,
                PumpRecordId = ev.SeqNum.ToString(),
                Rate = rate,
                Origin = MapOrigin(ev.EnumName("Commanded Rate Source")),
            });
        }

        _logger.LogDebug("Mapped {Count} Tandem temp basals", records.Count);
        return new TandemBasalSpans(records, unclosedFrom, runs, endUnknown, newest, overDateSet);
    }

    /// <summary>Whether the pump's clock was set between the two events in any way but a set of its time of day.</summary>
    private bool SetsDateBetween(TandemPumpEvent ev, TandemPumpEvent next) =>
        _clock.Changes.Any(change => change.TimePrior is null
            && (change.SequenceGroup, change.SequenceNumber).CompareTo((ev.SequenceGroup, ev.SeqNum)) > 0
            && (change.SequenceGroup, change.SequenceNumber).CompareTo((next.SequenceGroup, next.SeqNum)) < 0);

    private const string Kind = "basal";

    /// <summary>What the pump log holds in a 16-bit rate, in milliunits per hour, that is not set.</summary>
    /// <remarks>
    /// Captured <c>LID_BASAL_DELIVERY</c> events hold it in <c>tempRate</c> when no temp rate runs and in
    /// <c>algorithmRate</c> when the algorithm does not. None holds it in <c>commandedRate</c>, a field of the same
    /// type, but there it would read as 65.54 U/h, which no pump delivers.
    /// </remarks>
    private const double NotSet = ushort.MaxValue;

    /// <summary>The legacy id of the span <paramref name="ev"/> starts.</summary>
    public static string LegacyIdOf(TandemPumpKey pump, TandemPumpEvent ev) => LegacyIds.Of(Kind, TandemMapHelpers.EventKey(pump, ev));

    /// <summary>
    /// The place in the pump's log of the event an id of <see cref="LegacyIdOf"/> names, or null for any other
    /// id. Each pump and sequence group is a sequence of its own.
    /// </summary>
    public static SourcePosition? PositionOf(string legacyId) =>
        LegacyIds.KeyAfter(Kind, legacyId) is { } key ? TandemPumpKey.PositionOf(key) : null;

    private static TempBasalOrigin MapOrigin(string? source) => source switch
    {
        "Suspended" => TempBasalOrigin.Suspended,
        "Profile" => TempBasalOrigin.Scheduled,
        "Temp Rate" => TempBasalOrigin.Manual,
        "Algorithm" => TempBasalOrigin.Algorithm,
        "Temp Rate and Algorithm" => TempBasalOrigin.Algorithm,
        _ => TempBasalOrigin.Scheduled,
    };
}
