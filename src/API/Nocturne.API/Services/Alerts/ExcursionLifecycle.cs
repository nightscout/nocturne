using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The open excursion's acknowledgement, snooze, silence and repeats as the engine decides them
/// (docs/alerts/engine-semantics.md §6.5). The host stores them on its rows
/// (<c>alert_excursions.acknowledged_at</c>, <c>silenced_at</c> and <c>renotify_from</c>,
/// <c>alert_instances.snoozed_until</c>, <c>snooze_count</c>, <c>renotified_at</c> and
/// <c>renotify_count</c>), sends their rows' values in as the wire tracker, and writes back only the
/// post-state an action returned, through <see cref="Store"/> or the snooze, lapse and silence writes of
/// <c>IAlertRepository</c>.
/// </summary>
/// <param name="errors">Where its failures are counted.</param>
internal sealed class ExcursionLifecycle(AlertEngineErrors errors)
{
    /// <summary>
    /// The wire tracker of one open excursion's rows, or null when <paramref name="open"/> is false,
    /// which the engine refuses every action on. Only the state and the lifecycle fields matter to
    /// an action, so the excursion is the sentinel ordinal and <paramref name="now"/> its
    /// <c>updated_at</c>, which an action never reads.
    /// </summary>
    public static RustTrackerState? Tracker(
        bool open,
        DateTime? hysteresisStartedAt,
        DateTime? acknowledgedAt,
        DateTime? snoozedUntil,
        int snoozeCount,
        DateTime now,
        DateTime? silencedAt = null,
        int renotifyCount = 0,
        DateTime? renotifyFrom = null) =>
        open
            ? new RustTrackerState
            {
                State = hysteresisStartedAt is null ? TrackerPostState.Active : TrackerPostState.Hysteresis,
                ActiveExcursionOrdinal = 1,
                UpdatedAt = Utc(now),
                HysteresisStartedAt = Utc(hysteresisStartedAt),
                AcknowledgedAt = Utc(acknowledgedAt),
                SnoozedUntil = Utc(snoozedUntil),
                SnoozeCount = snoozeCount,
                SilencedSince = Utc(silencedAt),
                RenotifyCount = renotifyCount,
                RenotifyFrom = Utc(renotifyFrom),
            }
            : null;

    /// <summary>
    /// <see cref="Act"/> as a question whose answer is stored nowhere, such as what a clock face may
    /// offer on an alarm each time it is polled. It is not counted in <see cref="AlertEngineErrors"/>,
    /// whose figures are of the calls that decide an alarm, and a rejection reaches the caller
    /// unrecorded.
    /// </summary>
    public RustTrackerActResponse Ask(RustTrackerState? tracker, RustLifecycleAction action, DateTime now) =>
        RustAlertEngine.TrackerAct(new RustTrackerActRequest { Tracker = tracker, Now = Utc(now), Action = action });

    /// <summary>
    /// What <paramref name="action"/> makes of the excursion, as the engine decides it.
    /// <paramref name="ruleId"/>, the excursion's rule, is required by an action that carries a supersession.
    /// <paramref name="renotify"/> is the rule's repeat policy, which a repeat and every re-notification's level read.
    /// </summary>
    public RustTrackerActResponse Act(
        RustTrackerState? tracker, RustLifecycleAction action, DateTime now, Guid? ruleId = null,
        RustRenotify? renotify = null) =>
        errors.Track("tracker_act", () => RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = tracker,
            Now = Utc(now),
            Action = action,
            RuleId = ruleId,
            Renotify = renotify,
        }));

    /// <summary>
    /// <see cref="Act"/> under <paramref name="storedRenotify"/>, a rule's stored repeat policy. A
    /// policy the engine refuses, which no save writes, is dropped and the action runs with none: no
    /// repeat, and a re-notification at level 0 that moves no clock. <paramref name="refused"/> is then
    /// true, so a broken policy never holds back a release or a lapse.
    /// </summary>
    public RustTrackerActResponse ActUnderStoredPolicy(
        RustTrackerState? tracker, RustLifecycleAction action, DateTime now, Guid ruleId, string? storedRenotify,
        out bool refused)
    {
        refused = false;
        var renotify = RustEnvelopeMapper.BuildRenotify(AlertRenotify.FromStored(storedRenotify));
        if (renotify is null)
            return Act(tracker, action, now, ruleId);
        try
        {
            return Act(tracker, action, now, ruleId, renotify);
        }
        catch (RustAlertEngineException ex) when (ex.IsRenotifyRejection)
        {
            refused = true;
            return Act(tracker, action, now, ruleId);
        }
    }

    /// <summary>
    /// Writes an acknowledgement the engine recorded. The engine keeps the first instant, so an
    /// excursion already acknowledged keeps its <c>acknowledged_by</c> and origin with it.
    /// </summary>
    public static void Store(
        RustTrackerActResponse response, AlertExcursionEntity excursion, string acknowledgedBy, AcknowledgementOrigin? origin)
    {
        var post = response.Tracker!;
        if (post.AcknowledgedAt == Utc(excursion.AcknowledgedAt))
            return;
        excursion.AcknowledgedAt = post.AcknowledgedAt;
        excursion.AcknowledgedBy = acknowledgedBy;
        excursion.AcknowledgedApp = string.IsNullOrWhiteSpace(origin?.App) ? null : origin.App.Trim();
        excursion.AcknowledgementGivenAt = post.AcknowledgedAt is { } arrivedAt
            ? origin?.CredibleGivenAt(excursion.StartedAt, arrivedAt)
            : null;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value is { } v ? Utc(v) : null;
}
