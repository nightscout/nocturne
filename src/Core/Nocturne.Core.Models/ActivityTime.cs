namespace Nocturne.Core.Models;

/// <summary>The time an <see cref="Activity"/> carries, by the first of its fields that holds one.</summary>
public static class ActivityTime
{
    /// <summary><c>mills</c>, else <see cref="Client"/>, else <see cref="CreatedAt"/>; 0 for an activity that carries none.</summary>
    public static long MillsOf(Activity activity) =>
        activity.Mills > 0 ? activity.Mills
        : Client(activity) is > 0 and var client ? client
        : CreatedAt(activity) ?? 0;

    /// <summary>Whether the activity carries no time of its own. One dated at or before the Unix epoch carries none.</summary>
    public static bool IsUndated(Activity activity) => MillsOf(activity) <= 0;

    /// <summary><c>timestamp</c>, else xDrip's <c>timeStamp</c>; 0 for neither.</summary>
    public static long Client(Activity activity) =>
        activity.Timestamp is > 0 ? activity.Timestamp.Value
        : KeptField.LenientLong(activity.AdditionalProperties?.GetValueOrDefault("timeStamp"));

    public static long? CreatedAt(Activity activity) =>
        UploaderTimestamp.TryParse(activity.CreatedAt, out var createdAt)
            ? createdAt.ToUnixTimeMilliseconds()
            : null;
}
