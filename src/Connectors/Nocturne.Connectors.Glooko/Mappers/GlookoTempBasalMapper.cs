using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

public class GlookoTempBasalMapper
{
    private readonly string _connectorSource;
    private readonly ILogger _logger;
    private readonly GlookoTimeMapper _timeMapper;
    private readonly GlookoV2Spans _v2Spans;

    public GlookoTempBasalMapper(
        string connectorSource,
        GlookoTimeMapper timeMapper,
        ILogger logger)
    {
        _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
        _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _v2Spans = new GlookoV2Spans(connectorSource, timeMapper, logger);
    }

    public GlookoTempBasals TransformV3ToTempBasals(GlookoV3GraphResponse graphData)
    {
        var tempBasals = new List<TempBasal>();
        var skipped = 0;
        var unreadRates = new HashSet<string>();

        if (graphData?.Series == null)
            return new GlookoTempBasals(tempBasals, skipped);

        var series = graphData.Series;

        // SuspendBasal -> TempBasal with rate=0, origin=Suspended
        if (series.SuspendBasal != null)
            foreach (var suspend in Readable(series.SuspendBasal, "V3 suspendBasal", ref skipped))
            {
                var startTimestamp = _timeMapper.GetCorrectedGlookoTime(suspend.X);
                var durationSeconds = suspend.Duration ?? 0;
                var endTimestamp =
                    durationSeconds > 0
                        ? startTimestamp.AddSeconds(durationSeconds)
                        : (DateTime?)null;

                tempBasals.Add(
                    new TempBasal
                    {
                        StartTimestamp = startTimestamp,
                        EndTimestamp = endTimestamp,
                        Rate = 0.0,
                        ScheduledRate = null,
                        Origin = TempBasalOrigin.Suspended,
                        Device = null,
                        App = null,
                        LegacyId = GlookoTempBasalId.V3Suspend.Of(suspend.X),
                    }
                );
            }

        // LgsPlgs -> TempBasal with rate=0, origin=Algorithm or Suspended
        if (series.LgsPlgs != null)
            foreach (var lgsEvent in Readable(series.LgsPlgs, "V3 lgsPlgs", ref skipped))
            {
                var startTimestamp = _timeMapper.GetCorrectedGlookoTime(lgsEvent.X);
                var durationSeconds = lgsEvent.Duration ?? 0;
                var endTimestamp =
                    durationSeconds > 0
                        ? startTimestamp.AddSeconds(durationSeconds)
                        : (DateTime?)null;

                var origin = lgsEvent.EventType?.ToUpperInvariant() == "SUSPEND"
                    ? TempBasalOrigin.Suspended
                    : TempBasalOrigin.Algorithm;

                tempBasals.Add(
                    new TempBasal
                    {
                        StartTimestamp = startTimestamp,
                        EndTimestamp = endTimestamp,
                        Rate = 0.0,
                        ScheduledRate = null,
                        Origin = origin,
                        Device = null,
                        App = null,
                        LegacyId = GlookoTempBasalId.V3LgsPlgs.Of(lgsEvent.X),
                    }
                );
            }

        // TemporaryBasal -> TempBasal with actual rate, origin=Manual
        if (series.TemporaryBasal != null)
            foreach (var tempBasal in Readable(series.TemporaryBasal, "V3 temporaryBasal", ref skipped))
            {
                var startTimestamp = _timeMapper.GetCorrectedGlookoTime(tempBasal.X);
                var durationSeconds = tempBasal.Duration ?? 0;
                var endTimestamp =
                    durationSeconds > 0
                        ? startTimestamp.AddSeconds(durationSeconds)
                        : (DateTime?)null;

                var rate = tempBasal.Y;
                if (tempBasal.RateIsUnread)
                    unreadRates.Add(GlookoTempBasalId.V3Temporary.Of(tempBasal.X));

                tempBasals.Add(
                    new TempBasal
                    {
                        StartTimestamp = startTimestamp,
                        EndTimestamp = endTimestamp,
                        Rate = rate,
                        ScheduledRate = null,
                        Origin = TempBasalOrigin.Manual,
                        Device = null,
                        App = null,
                        LegacyId = GlookoTempBasalId.V3Temporary.Of(tempBasal.X),
                    }
                );
            }

        // ScheduledBasal -> TempBasal with actual delivered rate, origin=Scheduled.
        // Tandem Control-IQ (and similar algorithmic pumps) report algorithm-driven adjustments
        // through this same stream — the connector cannot tell algorithm output from a true
        // schedule rate without consulting the user's programmed basal_schedules. The
        // ingest-side publisher reclassifies these to Algorithm and resolves the correct
        // ScheduledRate when the delivered rate diverges from the programmed schedule, so we
        // leave ScheduledRate null here rather than asserting "delivered == scheduled".
        if (series.ScheduledBasal != null)
            foreach (var basal in Readable(series.ScheduledBasal, "V3 scheduledBasal", ref skipped).Where(b => !b.Interpolated))
            {
                var startTimestamp = _timeMapper.GetCorrectedGlookoTime(basal.X);
                var durationSeconds = basal.Duration ?? 0;
                var endTimestamp =
                    durationSeconds > 0
                        ? startTimestamp.AddSeconds(durationSeconds)
                        : (DateTime?)null;

                var rate = basal.Y;
                if (basal.RateIsUnread)
                    unreadRates.Add(GlookoTempBasalId.V3Scheduled.Of(basal.X));

                tempBasals.Add(
                    new TempBasal
                    {
                        StartTimestamp = startTimestamp,
                        EndTimestamp = endTimestamp,
                        Rate = rate,
                        ScheduledRate = null,
                        Origin = TempBasalOrigin.Scheduled,
                        Device = null,
                        App = null,
                        LegacyId = GlookoTempBasalId.V3Scheduled.Of(basal.X),
                    }
                );
            }

        (tempBasals, var leftOutIds) = WithoutUnknownsAtAKnownStart(tempBasals);

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} temp basals from v3 data",
            _connectorSource,
            tempBasals.Count
        );

        return new GlookoTempBasals(tempBasals, skipped) { LeftOutIds = leftOutIds, UnreadRateIds = unreadRates };
    }

    /// <inheritdoc cref="GlookoV2Spans.UnsettledFrom{T}"/>
    internal DateTime? UnsettledFrom<T>(IEnumerable<T?> records) where T : class, IGlookoV2Span =>
        _v2Spans.UnsettledFrom(records);

    public GlookoTempBasals TransformV2ToTempBasals(GlookoBatchData batchData)
    {
        var tempBasals = new List<TempBasal>();
        var skipped = 0;
        var unreadRates = new HashSet<string>();
        var times = new List<FeedRecord>();
        var generalStarts = new Dictionary<string, DateTime>();
        var deletedIds = new HashSet<string>();
        var replacedIds = new HashSet<string>();

        if (batchData == null)
            return new GlookoTempBasals(tempBasals, skipped);

        // TempBasals -> origin=Manual
        foreach (var span in Read(batchData.TempBasals, "V2 temp basal", GlookoTempBasalId.V2Temporary))
        {
            var rate = span.Record.Rate;
            if (span.Record.RateIsUnread)
                unreadRates.Add(GlookoTempBasalId.V2Temporary.Of(span.Raw.Ticks, span.Again));
            tempBasals.Add(
                new TempBasal
                {
                    StartTimestamp = span.Start,
                    EndTimestamp = span.End,
                    Rate = rate,
                    ScheduledRate = null,
                    Origin = TempBasalOrigin.Manual,
                    Device = null,
                    App = null,
                    LegacyId = GlookoTempBasalId.V2Temporary.Of(span.Raw.Ticks, span.Again),
                }
            );
        }

        // ScheduledBasals -> origin=Scheduled. See note on the v3 path above:
        // ScheduledRate is left null so the publisher can resolve it from the user's
        // programmed basal_schedules and reclassify algorithm-driven adjustments.
        foreach (var span in Read(batchData.ScheduledBasals, "V2 scheduled basal", GlookoTempBasalId.V2Scheduled))
        {
            var rate = span.Record.Rate;
            if (span.Record.RateIsUnread)
                unreadRates.Add(GlookoTempBasalId.V2Scheduled.Of(span.Raw.Ticks, span.Again));
            tempBasals.Add(
                new TempBasal
                {
                    StartTimestamp = span.Start,
                    EndTimestamp = span.End,
                    Rate = rate,
                    ScheduledRate = null,
                    Origin = TempBasalOrigin.Scheduled,
                    Device = null,
                    App = null,
                    LegacyId = GlookoTempBasalId.V2Scheduled.Of(span.Raw.Ticks, span.Again),
                }
            );
        }

        // SuspendBasals -> rate=0, origin=Suspended
        foreach (var span in Read(batchData.SuspendBasals, "V2 suspend basal", GlookoTempBasalId.V2Suspend))
        {
            tempBasals.Add(
                new TempBasal
                {
                    StartTimestamp = span.Start,
                    EndTimestamp = span.End,
                    Rate = 0.0,
                    ScheduledRate = null,
                    Origin = TempBasalOrigin.Suspended,
                    Device = null,
                    App = null,
                    LegacyId = GlookoTempBasalId.V2Suspend.Of(span.Raw.Ticks, span.Again),
                }
            );
        }

        (tempBasals, var leftOutIds) = WithoutUnknownsAtAKnownStart(tempBasals);

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} temp basals from v2 data (ScheduledBasals={ScheduledBasalCount}, TempBasals={TempBasalCount}, Suspends={SuspendCount})",
            _connectorSource,
            tempBasals.Count,
            batchData.ScheduledBasals?.Length ?? 0,
            batchData.TempBasals?.Length ?? 0,
            batchData.SuspendBasals?.Length ?? 0
        );

        return new GlookoTempBasals(tempBasals, skipped) { LeftOutIds = leftOutIds, UnreadRateIds = unreadRates, Times = times, GeneralStarts = generalStarts, DeletedIds = deletedIds, ReplacedIds = replacedIds };

        IReadOnlyList<GlookoV2Span<T>> Read<T>(T?[]? records, string recordType, GlookoTempBasalId kind)
            where T : class, IGlookoV2Span
        {
            var feed = _v2Spans.Read(records, recordType);
            skipped += feed.Skipped;
            times.AddRange(feed.Times);
            deletedIds.UnionWith(feed.Deleted.Select(raw => kind.Of(raw.Ticks)));
            replacedIds.UnionWith(feed.Replaced.Select(raw => kind.Of(raw.Ticks)));
            foreach (var span in feed.Spans)
                if (span.GeneralStart is { } general)
                    generalStarts[kind.Of(span.Raw.Ticks, span.Again)] = general;
            return feed.Spans;
        }
    }

    /// <summary>
    ///     Splits off the ids of the spans with no rate and no length that start with a known one. Such a span says
    ///     nothing of its own, and stored it could take the time of the known one. One that starts later is kept.
    /// </summary>
    private (List<TempBasal> Spans, HashSet<string> LeftOutIds) WithoutUnknownsAtAKnownStart(List<TempBasal> spans)
    {
        var knownStarts = spans.Where(span => span.Rate is not null).Select(span => span.StartTimestamp).ToHashSet();
        var leftOut = spans
            .Where(span => span is { Rate: null, EndTimestamp: null } && knownStarts.Contains(span.StartTimestamp))
            .ToHashSet();
        if (leftOut.Count == 0)
            return (spans, []);

        _logger.LogInformation(
            "[{ConnectorSource}] Left out {Count} basal records with no rate and no duration at the start of a known one",
            _connectorSource, leftOut.Count);
        return (
            spans.Where(span => !leftOut.Contains(span)).ToList(),
            leftOut.Select(span => span.LegacyId!).ToHashSet());
    }

    private IReadOnlyList<T> Readable<T>(T?[] records, string recordType, ref int skipped)
        where T : class
    {
        var readable = ConnectorFaults.NonNullRecords(records, _logger, _connectorSource, recordType);
        skipped += records.Length - readable.Count;
        return readable;
    }
}
