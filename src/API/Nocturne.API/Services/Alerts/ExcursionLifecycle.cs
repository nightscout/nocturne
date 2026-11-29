using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The open excursion's acknowledgement, snooze and silence as the engine decides them
/// (docs/alerts/engine-semantics.md §6.5). The host stores them on its rows
/// (<c>alert_excursions.acknowledged_at</c> and <c>silenced_at</c>, <c>alert_instances.snoozed_until</c>
/// and <c>snooze_count</c>), sends their rows' values in as the wire tracker, and writes back only the
/// post-state an action returned, through <see cref="Store(RustTrackerActResponse, AlertExcursionEntity, string)"/>,
/// <see cref="Store(RustTrackerActResponse, AlertInstanceEntity)"/>, or the lapse and silence writes of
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
        DateTime? silencedAt = null) =>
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
            }
            : null;

    /// <param name="ruleId">The excursion's rule; required by an action that carries a supersession.</param>
    public RustTrackerActResponse Act(
        RustTrackerState? tracker, RustLifecycleAction action, DateTime now, Guid? ruleId = null) =>
        errors.Track("tracker_act", () => RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = tracker,
            Now = Utc(now),
            Action = action,
            RuleId = ruleId,
        }));

    /// <summary>
    /// Writes an acknowledgement the engine recorded. The engine keeps the first instant, so an
    /// excursion already acknowledged keeps its <c>acknowledged_by</c> with it.
    /// </summary>
    public static void Store(RustTrackerActResponse response, AlertExcursionEntity excursion, string acknowledgedBy)
    {
        var post = response.Tracker!;
        if (post.AcknowledgedAt == Utc(excursion.AcknowledgedAt))
            return;
        excursion.AcknowledgedAt = post.AcknowledgedAt;
        excursion.AcknowledgedBy = acknowledgedBy;
    }

    /// <summary>Writes a snooze the engine recorded.</summary>
    public static void Store(RustTrackerActResponse response, AlertInstanceEntity instance)
    {
        var post = response.Tracker!;
        instance.SnoozedUntil = post.SnoozedUntil;
        instance.SnoozeCount = post.SnoozeCount;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value is { } v ? Utc(v) : null;
}
