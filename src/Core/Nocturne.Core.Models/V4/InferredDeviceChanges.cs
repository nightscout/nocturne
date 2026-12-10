namespace Nocturne.Core.Models.V4;

/// <summary>
/// The device changes inferred from a rise in a pump's reservoir or battery level, and which recorded
/// events are the same change.
/// </summary>
/// <remarks>
/// A rise is dated at the last reading of the old level and keeps the time of the reading that showed
/// it (<see cref="DeviceEvent.LatestPossibleMills"/>), so the real change lies between the two, which
/// are at most <see cref="LevelRiseMaxGap"/> apart. A recorded event of the same change kind in that
/// span, or within <see cref="Slack"/> of it on either side, is the same change. A sensor start
/// inferred from a warm-up gap has no span here: the inference is withdrawn once a recorded event
/// accounts for its gap.
/// </remarks>
public static class InferredDeviceChanges
{
    /// <summary>The longest time between two level readings across which a rise is dated.</summary>
    public static readonly TimeSpan LevelRiseMaxGap = TimeSpan.FromHours(1);

    /// <summary>How far outside its readings a recorded event of an inferred change can lie.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromHours(2);

    /// <summary>
    /// The furthest apart in time an inferred change and a recorded event of it can be: the widest
    /// span between its readings, and the slack.
    /// </summary>
    public static readonly TimeSpan Reach = LevelRiseMaxGap + Slack;

    /// <summary>
    /// Whether a recorded <paramref name="recorded"/> event can be the change an inferred
    /// <paramref name="inferred"/> event stands for. An insulin change refills the reservoir as a
    /// reservoir change does.
    /// </summary>
    public static bool IsSameChange(DeviceEventType inferred, DeviceEventType recorded) => inferred switch
    {
        DeviceEventType.ReservoirChange => recorded is DeviceEventType.ReservoirChange or DeviceEventType.InsulinChange,
        DeviceEventType.PumpBatteryChange => recorded is DeviceEventType.PumpBatteryChange,
        _ => false,
    };

    /// <summary>
    /// Whether a recorded event at <paramref name="recordedMills"/> lies in the span of a change
    /// inferred at <paramref name="inferredMills"/> and shown by the reading at
    /// <paramref name="latestPossibleMills"/>, or within <see cref="Slack"/> of it. With no
    /// <paramref name="latestPossibleMills"/> the span is the inferred time alone, and it is never
    /// longer than <see cref="LevelRiseMaxGap"/>, so no match lies beyond <see cref="Reach"/>.
    /// </summary>
    public static bool IsWithinSpan(long inferredMills, long? latestPossibleMills, long recordedMills)
    {
        var slack = (long)Slack.TotalMilliseconds;
        var latest = Math.Clamp(
            latestPossibleMills ?? inferredMills, inferredMills, inferredMills + (long)LevelRiseMaxGap.TotalMilliseconds);
        return recordedMills >= inferredMills - slack && recordedMills <= latest + slack;
    }
}
