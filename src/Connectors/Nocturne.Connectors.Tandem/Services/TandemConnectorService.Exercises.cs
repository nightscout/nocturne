using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Services;

/// <remarks>
/// An exercise is stored under its start event (<see cref="TandemUserModeMapper.ExerciseId"/>) and is
/// paired with its stop only when one read holds both. A sync starts at its watermarks, floored to the
/// day, so the stop of an exercise that ran past midnight comes in a read that does not hold its start.
/// For <see cref="ExerciseHoldLimit"/> after the start a sync reads the start's days again
/// (<see cref="ReadHeldExercisesAsync"/>), and the exercises stored open before that was so are read once
/// more (<see cref="ReadOpenExercisesAgainAsync"/>). Those extra days reach only the exercises: no other
/// record, the basal reconcile or the pump's position reads them.
/// </remarks>
public partial class TandemConnectorService
{
    /// <summary>How long after an exercise started a sync goes on reading its start again.</summary>
    internal static readonly TimeSpan ExerciseHoldLimit = StateSpanLongestRun.Of(StateSpanCategory.Exercise)!.Value;

    /// <summary>The most pump-log windows the one read of the exercises stored open asks for in one sync.</summary>
    internal const int ReadAgainWindowsPerSync = 4;

    /// <summary>The events the reads of exercises alone ask the pump log for.</summary>
    private static readonly int[] UserModeEventIds = TandemEventClasses.IdsOf(TandemEventClass.UserMode);

    /// <summary>
    /// Whether the run follows exercises past its own window: an ordinary sync that publishes state spans.
    /// A range and a re-correction read what they were asked for.
    /// </summary>
    private bool FollowsExercises(SyncRequest request, HashSet<SyncDataType> activeTypes) =>
        request.To is null && !Recorrecting && activeTypes.Contains(SyncDataType.StateSpans)
        && Publisher is { IsAvailable: true };

    /// <summary>
    /// The pump's stored exercises that have not ended, by id, each with its start, or <c>null</c> when the
    /// store did not answer.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DateTime>?> OpenExercisesAsync(
        TandemPumpKey pump, CancellationToken cancellationToken)
    {
        // Stryker disable once String : the text only names the read in a log line
        var open = await ReadStateBestEffortAsync<IReadOnlyDictionary<string, DateTime>?>(
            "read the exercises that have not ended; not reading their starts again",
            null,
            async () => await Publisher!.Metadata.GetOpenStateSpansAsync(
                ConnectorSource, StateSpanCategory.Exercise, cancellationToken),
            cancellationToken);
        return open?.Where(row => TandemUserModeMapper.IsExerciseOf(pump, row.Key))
            .ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// The events of the days from the start of each exercise that may still be running, back no more than
    /// <see cref="ExerciseHoldLimit"/>, up to the day before <paramref name="fetchFrom"/>, or <c>null</c>
    /// when those days hold no event or were not all answered. Those exercises are the pump's stored ones in
    /// <paramref name="open"/> and those <paramref name="position"/> says the last runs read running.
    /// </summary>
    private async Task<HeldExercises?> ReadHeldExercisesAsync(
        TandemConstants.RegionUrls region, string pumperId, TandemBffPump device, TandemPumpKey pump,
        TandemTimeResolver time, IReadOnlyDictionary<string, DateTime> open, TandemPosition? position,
        DateTime fetchFrom, DateTime now, TandemConnectorConfiguration config, TokenSession session,
        CancellationToken cancellationToken)
    {
        var since = now - ExerciseHoldLimit;
        var held = open.Where(row => row.Value >= since).ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
        var carried = StillHeld(position?.Running, now).Where(running => TandemUserModeMapper.IsExerciseOf(pump, running.Id)).ToList();
        foreach (var running in carried)
            held.TryAdd(running.Id, running.Start);
        if (held.Count == 0)
            return null;

        var from = PumpDate(held.Values.Min(), time);
        if (FirstEvent(device, time) is { } first)
            from = TimeBounds.Later(from, PumpDate(first, time));
        var read = await FetchEventsAsync(
            region, pumperId, device.AssignmentId, Chunk(from, fetchFrom.Date.AddDays(-1)), UserModeEventIds, config,
            session, cancellationToken, filterOnClient: true);
        if (!read.Answered)
            _logger.LogWarning(
                "[{Source}] The days from {From:yyyy-MM-dd} that running exercises started on were not answered; the next sync reads them again",
                ConnectorSource, from);
        if (read.Events.Count == 0 || !read.Answered)
            return null;

        return new HeldExercises(
            held.Keys.ToHashSet(StringComparer.Ordinal), open, read.Events, carried.Count > 0 ? carried.Min(c => c.Start) : null);
    }

    /// <summary>
    /// Those of <paramref name="running"/> that started within <see cref="ExerciseHoldLimit"/> of <paramref name="now"/>.
    /// </summary>
    private static List<TandemRunningExercise> StillHeld(IReadOnlyList<TandemRunningExercise>? running, DateTime now) =>
        [.. (running ?? []).Where(exercise => exercise.Start >= now - ExerciseHoldLimit)];

    /// <summary>
    /// The exercises a run publishes, and those it read running. A run reads its own events
    /// (<paramref name="own"/>) and the held days (<see cref="ReadHeldExercisesAsync"/>) as one list, so a start
    /// held and a stop of its own make one exercise. It publishes those of its own events, those of the held
    /// days that ended or that no row holds open, and those that started with or after the earliest the last runs read
    /// running. A run that did not read up to the pump's newest event, with
    /// every window answered (<paramref name="readToNewest"/>), publishes none that has not ended, since its stop
    /// can lie past what the run read, and the row stored under its id may hold that end. Those it read running
    /// are kept all the same, so the next run holds their starts. A run that did not read the held days keeps
    /// every one the last runs read running (<paramref name="wasRunning"/>), while it is held, and adds the one
    /// that starts in its own events: it did not read the days a stop of them can lie in. A stop alone does not
    /// end one: the next run reads the start again and pairs it with that stop, in the held days or in its own
    /// first day. The run's own <paramref name="clockChanges"/> serve the
    /// held days too: every answered window returns every clock change (<see cref="TandemPumpClock"/>).
    /// </summary>
    private (List<StateSpan>? Publish, List<TandemRunningExercise> Running) ExercisesOf(
        TandemPumpKey pump, List<StateSpan>? own, IReadOnlyList<TandemPumpEvent> events,
        IReadOnlyList<TandemPumpEvent> clockChanges, HeldExercises? held,
        IReadOnlyList<TandemRunningExercise>? wasRunning, TandemTimeResolver time, DateTime now, bool readToNewest,
        TandemReadGaps gaps)
    {
        if (held is null)
        {
            List<TandemRunningExercise> kept = [.. StillHeld(wasRunning, now)];
            kept.AddRange(RunningOf(own).Where(running => kept.TrueForAll(k => k.Id != running.Id)));
            return (Published(own, readToNewest), kept);
        }

        HashSet<string> ownIds = [.. (own ?? []).Select(span => span.OriginalId!)];
        List<TandemPumpEvent> all = [.. events.Concat(held.Events).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
        var read = new TandemUserModeMapper(_logger, TandemPumpClock.Of(time, all, clockChanges), pump).Map(all.Where(IsUserMode), gaps).ToList();
        var spans = read.Where(span => ownIds.Contains(span.OriginalId!)
            || (held.Ids.Contains(span.OriginalId!)
                && (span.EndTimestamp is not null || !held.Open.ContainsKey(span.OriginalId!)))
            || (span.StartTimestamp >= held.CarriedFrom && !held.Open.ContainsKey(span.OriginalId!))).ToList();

        return (Published(spans, readToNewest), [.. RunningOf(read)]);
    }

    /// <summary>
    /// The exercises of <paramref name="spans"/> a run publishes: all of them when it read up to the pump's
    /// newest event (<see cref="ExercisesOf"/>), and otherwise those that ended.
    /// </summary>
    private static List<StateSpan>? Published(List<StateSpan>? spans, bool readToNewest) =>
        spans is null || readToNewest ? spans : [.. spans.Where(span => span.EndTimestamp is not null)];

    /// <summary>The exercises of <paramref name="spans"/> that have not ended.</summary>
    private static IEnumerable<TandemRunningExercise> RunningOf(IEnumerable<StateSpan>? spans) =>
        (spans ?? []).Where(span => span.EndTimestamp is null)
            .Select(span => new TandemRunningExercise(span.OriginalId!, span.StartTimestamp));

    /// <summary>
    /// Reads the pump's log again, once, from the start of each of its stored exercises that has not ended
    /// and started before <see cref="ExerciseHoldLimit"/>, for the stop or the next start that ends it, and
    /// publishes each one that ends (<paramref name="open"/> holds them all). Each read goes on past the start
    /// until the exercise ends or the read reaches the pump's newest event: a read that stopped short could not
    /// tell a running exercise from one whose stop lies further on. One that does not end there stays open.
    /// </summary>
    /// <remarks>
    /// A sync asks for <see cref="ReadAgainWindowsPerSync"/> windows at most, and the next sync goes on
    /// where it stopped. Starts on neighbouring days are read as one stretch, and a gap starts a new one, so
    /// no stop is paired across days that were not read. Where it got to is kept when the publish was taken; once
    /// every exercise was read, it is never done again. A window that was not answered counts as a failed sync
    /// for the exercise it was asked for (<see cref="TandemExerciseReadAgain.Failed"/>), kept even when the
    /// publish was not taken; after <see cref="TandemFailedSyncs.Limit"/> of them in a row over
    /// <see cref="TandemFailedSyncs.MinimumSpan"/> the exercise is given up, logged, and the read moves past it
    /// as if it had been read. An exercise a sync runs out of windows in is kept (<see cref="TandemExerciseReadAgain.On"/>), and the next sync reads its
    /// start's days again and goes on from the day after the last one read, so no window is asked for twice
    /// past them. A window that reached the newest event but held an event dated ahead of now
    /// (<see cref="DropEventsAhead"/>) does not count as read: its exercise is kept the same way and the window
    /// is read again by a later sync, since the stop dropped may be the one that ends it. An exercise that
    /// started on or after <paramref name="coveredFrom"/>, the first day of the run's own read when every window
    /// of it was answered, was paired there and is not read again.
    /// </remarks>
    private async Task ReadOpenExercisesAgainAsync(
        TandemConstants.RegionUrls region, string pumperId, TandemBffPump device, TandemPumpKey pump,
        TandemTimeResolver time, IReadOnlyDictionary<string, DateTime> open, DateTime? coveredFrom,
        HashSet<SyncDataType> activeTypes, DateTime ceiling, DateTime now, SyncResult result,
        TandemConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        var key = TandemExerciseReadAgain.StateKey(device.AssignmentId);
        // Stryker disable once String : the text only names the read in a log line
        var state = await ReadStateBestEffortAsync(
            "read how far the open exercises were read again; not reading them",
            new TandemExerciseReadAgain(Done: true, After: null),
            async () => await VendorStateAsync<TandemExerciseReadAgain>(key, cancellationToken),
            cancellationToken);
        if (state is { Done: true })
            return;

        var since = now - ExerciseHoldLimit;
        List<KeyValuePair<string, DateTime>> rows =
        [
            .. open.Where(row => row.Value < since && (state?.After is not { } after || after.Precedes(row.Value, row.Key)))
                .OrderBy(row => row.Value).ThenBy(row => row.Key, StringComparer.Ordinal),
        ];
        var first = FirstEvent(device, time) is { } firstEvent ? PumpDate(firstEvent, time) : (DateTime?)null;
        var last = PumpDate(ceiling, time);

        var after = state?.After;
        var on = state?.On;
        TandemFailedSyncs? failed = null;
        var closed = new List<StateSpan>();
        var windows = 0;
        var i = 0;
        while (i < rows.Count && windows < ReadAgainWindowsPerSync)
        {
            var startDay = PumpDate(rows[i].Value, time);
            if (startDay < first || startDay > last || startDay >= coveredFrom)
            {
                after = new TandemExerciseReadAfter(rows[i].Value, rows[i].Key);
                i++;
                continue;
            }

            var cursor = TimeBounds.Later(startDay.AddDays(-1), first);
            (DateTime From, DateTime Through)? startDays = null;
            if (on is not null && on.Id == rows[i].Key)
            {
                startDays = (cursor, startDay);
                cursor = on.Through.AddDays(1);
            }

            List<TandemPumpEvent> events = [];
            List<TandemPumpEvent> clockChanges = [];
            List<TandemPumpEvent> anchors = [];
            List<TandemPumpEvent> untimed = [];
            var settled = false;
            var unanswered = false;
            while (windows < ReadAgainWindowsPerSync)
            {
                var (from, through) = startDays
                    ?? (cursor, TimeBounds.Earlier(last, cursor.AddDays(TandemConstants.PumpLogsWindowDays - 1)));
                var read = await FetchEventsAsync(
                    region, pumperId, device.AssignmentId, [(from, through)], UserModeEventIds, config, session,
                    cancellationToken, filterOnClient: true);
                windows++;
                if (!read.Answered)
                {
                    unanswered = true;
                    break;
                }

                events = [.. events.Concat(read.Events).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
                clockChanges = [.. clockChanges.Concat(read.ClockChanges).DistinctBy(e => (e.SequenceGroup, e.SeqNum))];
                anchors.AddRange(read.Anchors);
                untimed.AddRange(read.Untimed);
                if (startDays is not null)
                {
                    startDays = null;
                    continue;
                }

                var clock = TandemPumpClock.Of(time, events.Concat(anchors), clockChanges);
                var credible = DropEventsAhead(events, clock, now).Count == 0;
                var spans = new TandemUserModeMapper(_logger, clock, pump)
                    .Map(events.Where(IsUserMode), new TandemReadGaps([], untimed, clock.Changes))
                    .ToDictionary(span => span.OriginalId!, StringComparer.Ordinal);
                var reachedNewest = through >= last && credible;
                while (i < rows.Count && PumpDate(rows[i].Value, time) <= through)
                {
                    var (id, startAt) = rows[i];
                    if (spans.TryGetValue(id, out var span) && span.EndTimestamp is not null)
                        closed.Add(span);
                    else if (!reachedNewest && (span is not null || PumpDate(startAt, time).AddDays(1) > through))
                        break;

                    after = new TandemExerciseReadAfter(startAt, id);
                    i++;
                }

                if (reachedNewest || i >= rows.Count || PumpDate(rows[i].Value, time) > through.AddDays(1))
                {
                    settled = true;
                    break;
                }

                if (through >= last)
                    break;
                cursor = through.AddDays(1);
            }

            if (unanswered)
            {
                failed = TandemFailedSyncs.After(state?.Failed, rows[i].Key, now);
                if (!failed.GivesUpAt(now))
                    break;

                _logger.LogWarning(
                    "[{Source}] Gave up reading open exercise {Exercise}, started {Start:yyyy-MM-dd HH:mm} UTC, of device {Device} again after {Syncs} failed syncs",
                    ConnectorSource, rows[i].Key, rows[i].Value, device.AssignmentId, failed.Count);
                after = new TandemExerciseReadAfter(rows[i].Value, rows[i].Key);
                if (on?.Id == rows[i].Key)
                    on = null;
                failed = null;
                i++;
                continue;
            }

            if (!settled)
            {
                on = new TandemExerciseReadOn(rows[i].Key, cursor.AddDays(-1));
                break;
            }

            on = null;
        }

        // Stryker disable once Statement,String : a log line
        _logger.LogInformation(
            "[{Source}] Read {Read} of {Open} open exercises of device {Device} again in {Windows} windows; {Closed} ended",
            ConnectorSource, i, rows.Count, device.AssignmentId, windows, closed.Count);

        // Stryker disable once String : the text only names the publish in a log line
        var published = closed.Count == 0
            || await PublishRecordTypeAsync(result, activeTypes, closed, config, cancellationToken, context: "read again");
        if (!published && failed is null)
            return;

        var recorded = published
            ? new TandemExerciseReadAgain(i >= rows.Count, after, on, failed)
            : (state ?? new TandemExerciseReadAgain(false, null)) with { Failed = failed };
        // Stryker disable once String : the text only names the write in a log line
        await WriteStateBestEffortAsync(
            "record how far the open exercises were read again",
            () => SetVendorStateAsync(key, recorded, cancellationToken),
            cancellationToken);
    }

    /// <summary>The pump's own date at <paramref name="utc"/>, the date the pump-logs API is read by.</summary>
    private static DateTime PumpDate(DateTime utc, TandemTimeResolver time) => (utc + time.OffsetAt(utc)).Date;

    private static bool IsUserMode(TandemPumpEvent ev) => TandemEventClasses.ForEvent(ev) == TandemEventClass.UserMode;

    /// <summary>The events of the held days (<see cref="ReadHeldExercisesAsync"/>).</summary>
    /// <param name="Ids">The exercises held.</param>
    /// <param name="Open">The pump's stored exercises that have not ended.</param>
    /// <param name="Events">The events read.</param>
    /// <param name="CarriedFrom">When the earliest exercise the position held started, if it held one.</param>
    private sealed record HeldExercises(
        IReadOnlySet<string> Ids, IReadOnlyDictionary<string, DateTime> Open, List<TandemPumpEvent> Events,
        DateTime? CarriedFrom);
}
