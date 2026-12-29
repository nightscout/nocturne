using Nocturne.Core.Models;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// The one reading of a tracker's timeline: when each notification threshold fires and why a run
/// that ended was over. The alert rules <see cref="TrackerAlertRuleSyncService"/> synthesises and
/// the level a client shows for a running instance both come from here, so a pill can never light
/// at a different moment from the alert it stands for. It also decides when a run shows at a
/// dashboard visibility.
/// </summary>
public static class TrackerSchedule
{
    /// <summary>
    /// Minutes from the instance's reference time (start for Duration, scheduled time for Event) at
    /// which a threshold fires. Event thresholds are relative to the scheduled time, negative meaning
    /// before; Duration thresholds are relative to the start, and a negative one means that many
    /// hours before the lifespan ends. Null when a negative Duration threshold has no lifespan to
    /// count back from.
    /// </summary>
    public static int? OffsetMinutes(TrackerMode mode, int? lifespanHours, int thresholdHours)
    {
        if (mode == TrackerMode.Event || thresholdHours >= 0)
            return Minutes(thresholdHours);

        if (lifespanHours is not { } lifespan)
            return null;

        return Minutes((long)lifespan + thresholdHours);
    }

    private static int Minutes(long hours) => (int)Math.Clamp(hours * 60, int.MinValue, int.MaxValue);

    /// <summary>
    /// The instant <paramref name="threshold"/> fires for <paramref name="instance"/>, or null when it
    /// never can: a misconfigured negative threshold, an Event instance with no scheduled time, or an
    /// instant past the last date there is.
    /// </summary>
    public static DateTime? FiresAt(TrackerInstance instance, TrackerNotificationThreshold threshold)
    {
        var definition = instance.Definition;
        var reference = definition.Mode == TrackerMode.Event ? instance.ScheduledAt : instance.StartedAt;
        if (reference is not { } referenceAt)
            return null;

        return OffsetMinutes(definition.Mode, definition.LifespanHours, threshold.Hours) is { } minutes
            ? referenceAt.AddHoursOrNull(minutes / 60)
            : null;
    }

    /// <summary>
    /// The level a running <paramref name="instance"/> has reached at <paramref name="at"/>: the
    /// highest urgency among the thresholds that fire at or before it, or null before the first fires.
    /// </summary>
    public static NotificationUrgency? UrgencyAt(TrackerInstance instance, DateTime at) =>
        instance.Definition.NotificationThresholds
            .Where(t => FiresAt(instance, t) is { } firesAt && firesAt <= at)
            .Select(t => (NotificationUrgency?)t.Urgency)
            .Max();

    /// <summary>
    /// The instant <paramref name="instance"/> starts showing at <paramref name="visibility"/>, or null
    /// when it never does. Always shows from the start of the run, Off never, and a step threshold
    /// from the first step at or above it to fire; a run with no such step never shows there, and a
    /// run before its first step shows only at Always.
    /// </summary>
    public static DateTime? ShownFrom(TrackerInstance instance, DashboardVisibility visibility)
    {
        NotificationUrgency least;
        switch (visibility)
        {
            case DashboardVisibility.Off:
                return null;
            case DashboardVisibility.Always:
                return instance.StartedAt;
            case DashboardVisibility.Info:
                least = NotificationUrgency.Info;
                break;
            case DashboardVisibility.Warn:
                least = NotificationUrgency.Warn;
                break;
            case DashboardVisibility.Hazard:
                least = NotificationUrgency.Hazard;
                break;
            case DashboardVisibility.Urgent:
                least = NotificationUrgency.Urgent;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(visibility), visibility, null);
        }

        return instance.Definition.NotificationThresholds
            .Where(t => t.Urgency >= least)
            .Select(t => FiresAt(instance, t))
            .Min();
    }

    /// <summary>Whether <paramref name="instance"/> shows at <paramref name="visibility"/> at <paramref name="at"/>.</summary>
    public static bool ShowsAt(TrackerInstance instance, DashboardVisibility visibility, DateTime at) =>
        ShownFrom(instance, visibility) is { } from && from <= at;

    /// <summary>
    /// Why a run that was ended by a newer one is over, as the history reads it: a run that reached its
    /// lifespan expired, one replaced before that was replaced early, and one with no lifespan has no
    /// term to have reached, so it is a plain completion.
    /// </summary>
    public static CompletionReason ReasonForReplacement(int? lifespanHours, DateTime startedAt, DateTime endedAt)
    {
        if (lifespanHours is not { } lifespan || lifespan <= 0)
            return CompletionReason.Completed;

        return (endedAt - startedAt).TotalHours >= lifespan
            ? CompletionReason.Expired
            : CompletionReason.ReplacedEarly;
    }
}
