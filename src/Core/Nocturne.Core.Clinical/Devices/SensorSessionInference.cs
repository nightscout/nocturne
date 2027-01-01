using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Devices;

/// <summary>A sensor session start read off a warm-up gap in one CGM's readings.</summary>
/// <param name="StartedAt">When the new sensor was inserted: one warm-up before readings resumed.</param>
/// <param name="LastReadingBefore">The old sensor's last reading.</param>
/// <param name="FirstReadingAfter">The new sensor's first reading.</param>
public readonly record struct InferredSensorStart(DateTime StartedAt, DateTime LastReadingBefore, DateTime FirstReadingAfter);

/// <summary>
/// Finds sensor changes in one CGM's readings from the silence a new sensor keeps while it warms
/// up. A gap is taken as a change when it is as long as the CGM's
/// <see cref="CgmProperties.WarmupMinutes"/> and either matches that warm-up closely
/// (<see cref="WarmupTolerance"/>) or has a warming-up sensor report inside it
/// (<see cref="IsWarmupSignature"/>); a longer gap with no report is a dropout. The series must be
/// one device's own readings, since a second CGM worn across the change fills the gap.
/// </summary>
public static class SensorSessionInference
{
    /// <summary>
    /// The longest a sensor change is taken to add to the warm-up: removing the old sensor and
    /// inserting the new one. A longer gap is an outage, or a break between sensors.
    /// </summary>
    public static readonly TimeSpan MaxChangeTime = TimeSpan.FromHours(6);

    /// <summary>
    /// How far past the CGM's warm-up a gap can run and still match it by length alone. A longer gap
    /// is taken as a change only with a warming-up report (<see cref="IsWarmupSignature"/>).
    /// </summary>
    public static readonly TimeSpan WarmupTolerance = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How close an inferred start may sit to a session event inference defers to before the cleanup
    /// withdraws it as a second record of the same change.
    /// </summary>
    public static readonly TimeSpan UploaderRecordSlack = TimeSpan.FromHours(24);

    /// <summary>
    /// How far back from the pass an uploader's own session event defers inference for its CGM
    /// (<see cref="IsDeferred"/>).
    /// </summary>
    public static readonly TimeSpan DeferralWindow = TimeSpan.FromDays(30);

    /// <summary>
    /// How long readings must have resumed before a gap is judged. A phone that reconnects after a
    /// dropout backfills the missed readings within minutes of the first live one, and the gap
    /// closes.
    /// </summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromHours(1);

    /// <summary>
    /// How far either side of a gap a recorded session event still accounts for it, since a change
    /// is often logged before the old sensor comes off or once the new one is warm.
    /// </summary>
    public static readonly TimeSpan RecordedEventSlack = TimeSpan.FromHours(2);

    /// <summary>
    /// The device events that mark a new sensor session. A transmitter and sensor insert, which the
    /// sensor age leaves out (<see cref="DeviceRenewals"/>), is one: inference must not add a second start beside it.
    /// </summary>
    public static readonly IReadOnlyCollection<DeviceEventType> SessionEventTypes =
        [DeviceEventType.SensorStart, DeviceEventType.SensorChange, DeviceEventType.TransmitterSensorInsert];

    /// <summary>
    /// How far apart two records of one sensor change can land: deduplication's wide matching window,
    /// and the spread of an uploader logging a sensor change and a sensor start for the same insertion.
    /// </summary>
    public static readonly TimeSpan CopySpread = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The sensor sessions <paramref name="events"/> record, oldest first: of a run of session events
    /// each within <see cref="CopySpread"/> of the one before, only the first.
    /// </summary>
    public static IReadOnlyList<DeviceEvent> DistinctSessions(IEnumerable<DeviceEvent> events)
    {
        var sessions = new List<DeviceEvent>();
        DateTime? previous = null;
        foreach (var e in events.Where(e => SessionEventTypes.Contains(e.EventType)).OrderBy(e => e.Timestamp))
        {
            if (previous is null || e.Timestamp - previous > CopySpread)
                sessions.Add(e);
            previous = e.Timestamp;
        }
        return sessions;
    }

    /// <summary>
    /// Whether a session event is one inference defers to: any a pass did not write itself, from an
    /// uploader or a person. A person's entry counts because AAPS and Loop upload their changes with
    /// no data source (<see cref="DeviceEventPrecedence"/>), so nothing separates them from one.
    /// </summary>
    public static bool IsDeferredTo(DeviceEvent e)
        => SessionEventTypes.Contains(e.EventType) && !DeviceEventPrecedence.IsInferred(e.IsInferred, e.DataSource);

    /// <summary>
    /// Whether an event inference defers to (<see cref="IsDeferredTo"/>) landed in the
    /// <see cref="DeferralWindow"/> before <paramref name="now"/>, so nothing is inferred for its CGM.
    /// </summary>
    /// <param name="sessionEvents">The session events recorded for the CGM, or unattributed.</param>
    /// <param name="now">The pass's current UTC time.</param>
    public static bool IsDeferred(IEnumerable<DeviceEvent> sessionEvents, DateTime now)
        => sessionEvents.Any(e => IsDeferredTo(e) && e.Timestamp >= now - DeferralWindow && e.Timestamp <= now);

    /// <summary>
    /// Whether a gap between <paramref name="before"/> and <paramref name="after"/> is a new sensor
    /// warming up rather than a dropout: it is within <see cref="WarmupTolerance"/> of the CGM's
    /// warm-up, or a sensor reported itself warming up within the gap.
    /// </summary>
    private static bool IsWarmupSignature(
        DateTime before, DateTime after, TimeSpan warmup, IReadOnlyList<DateTime> warmingUpReports)
        => after - before <= warmup + WarmupTolerance
            || warmingUpReports.Any(r => r >= before && r <= after);

    /// <param name="readings">Timestamps of one CGM's readings with a value, in any order.</param>
    /// <param name="cgm">The CGM's catalog properties.</param>
    /// <param name="recordedSessionEvents">Timestamps of sensor starts and changes already recorded
    /// for the CGM by an uploader or the user. A gap one of these accounts for is not inferred.</param>
    /// <param name="warmingUpReports">Timestamps of the reports of this CGM warming up.</param>
    /// <param name="now">The current UTC time.</param>
    /// <param name="valueless">Timestamps of the CGM's readings without a value. Some uploaders send them
    /// while a sensor warms up, so a gap between the <paramref name="readings"/> counts as well as a
    /// silence. A silence wins over the gap around it: a failing sensor can send them up to the change,
    /// and the gap is then too long to match the warm-up.</param>
    public static IReadOnlyList<InferredSensorStart> Detect(
        IEnumerable<DateTime> readings,
        CgmProperties cgm,
        IEnumerable<DateTime> recordedSessionEvents,
        IEnumerable<DateTime> warmingUpReports,
        DateTime now,
        IEnumerable<DateTime>? valueless = null)
    {
        var valued = readings.ToList();
        var recorded = recordedSessionEvents.ToList();
        var reports = warmingUpReports.ToList();

        var silences = Gaps([.. valued, .. valueless ?? []], cgm, recorded, reports, now);
        var gaps = Gaps(valued, cgm, recorded, reports, now)
            .Where(g => !silences.Any(s => s.LastReadingBefore >= g.LastReadingBefore && s.FirstReadingAfter <= g.FirstReadingAfter));

        return [.. silences.Concat(gaps).OrderBy(s => s.StartedAt)];
    }

    private static List<InferredSensorStart> Gaps(
        IEnumerable<DateTime> readings, CgmProperties cgm, IReadOnlyList<DateTime> recorded,
        IReadOnlyList<DateTime> reports, DateTime now)
    {
        var warmup = TimeSpan.FromMinutes(cgm.WarmupMinutes);
        var times = readings.Distinct().Order().ToList();
        var starts = new List<InferredSensorStart>();

        for (var i = 1; i < times.Count; i++)
        {
            var before = times[i - 1];
            var after = times[i];
            var gap = after - before;

            if (gap < warmup || gap > warmup + MaxChangeTime || now - after < SettleTime)
                continue;

            if (!IsWarmupSignature(before, after, warmup, reports))
                continue;

            if (recorded.Any(e => e >= before - RecordedEventSlack && e <= after + RecordedEventSlack))
                continue;

            starts.Add(new InferredSensorStart(after - warmup, before, after));
        }

        return starts;
    }
}
