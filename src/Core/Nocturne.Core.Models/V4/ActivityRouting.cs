namespace Nocturne.Core.Models.V4;

/// <summary>
/// Where a legacy <see cref="Activity"/> is stored, and the sleep session key it carries when it is
/// stored as one. Both the activity write and a connector that reads the same records from a
/// dedicated endpoint call these, so the two paths cannot name one record two ways.
/// </summary>
public static class ActivityRouting
{
    private static readonly string[] SleepTypes = ["sleep", "nap", "rest", "sleeping"];

    /// <summary>
    /// The <c>Source</c> of every sleep session an activity projects: the half of its
    /// (Source, OriginalId) dedup key an activity does not carry.
    /// </summary>
    public const SleepSource SleepSessionSource = SleepSource.Manual;

    /// <summary>
    /// Case-insensitive exact match against the sleep types. Types that merely contain a sleep word
    /// ("restaurant", "rest day", "snap") do not match.
    /// </summary>
    public static bool IsSleepType(string? activityType)
    {
        if (string.IsNullOrEmpty(activityType))
            return false;

        return SleepTypes.Contains(activityType.ToLowerInvariant());
    }

    public static ActivityDestination Classify(Activity activity)
    {
        var props = activity.AdditionalProperties;
        if (props != null && props.ContainsKey("bpm"))
            return ActivityDestination.HeartRate;
        if (props != null
            && (props.ContainsKey("metric")
                || (props.ContainsKey("steps")
                    && string.Equals(activity.Type, StepCount.XDripStepsTotalType, StringComparison.OrdinalIgnoreCase))))
            return ActivityDestination.StepCount;
        if (IsSleepType(activity.Type))
            return ActivityDestination.SleepSession;
        return ActivityDestination.StateSpan;
    }

    /// <summary>
    /// The id a sleep session goes by as an activity, which is the source record id it is stored under.
    /// </summary>
    public static string? SleepActivityId(SleepSession session) => session.Id ?? session.OriginalId;

    /// <summary>
    /// Keys <paramref name="session"/> as the sleep session of the activity whose id is
    /// <paramref name="activityId"/>: a fresh id, so the store finds an earlier copy by
    /// (<see cref="SleepSessionSource"/>, <paramref name="activityId"/>) and keeps its id.
    /// </summary>
    public static void KeySleepSession(SleepSession session, string? activityId)
    {
        session.Id = null;
        session.Source = SleepSessionSource;
        session.OriginalId = activityId;
    }
}
