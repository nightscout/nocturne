namespace Nocturne.Core.Models;

/// <summary>
/// How far ahead of the server a glucose reading may be dated before it is refused where it is written.
/// </summary>
/// <remarks>
/// <para>
/// The margin is wider than any UTC offset (the widest is +14 hours), so an uploader whose clock or
/// time zone is set wrong never loses a reading to it: such a reading is stored and can be redated.
/// A reading dated further ahead was not taken yet. It comes from a fault that read the time wrong,
/// such as an uploader's backfill that dated 400 mg/dL readings between 2080 and 2161. Stored, such a
/// reading stays the newest reading until its date.
/// </para>
/// <para>
/// A legacy batch upload and a connector's batch drop only their refused readings and store the rest,
/// because an uploader that is refused a whole batch sends it again and again. A legacy write or edit of one
/// reading, and any V4 write of a sensor or meter reading or a calibration, is refused with a 400, as V4 refuses
/// a request with any invalid item. A legacy edit that keeps the date a reading is stored under is not refused.
/// </para>
/// <para>
/// <see cref="DeviceClockSkew"/> is the narrower bound a stored reading is believed under.
/// </para>
/// </remarks>
public static class FutureDatedReadings
{
    public static readonly TimeSpan Margin = TimeSpan.FromHours(24);

    /// <summary>The message a write of one refused reading is answered with.</summary>
    public const string Message = "The timestamp is more than 24 hours after the server time";

    /// <summary>Whether a reading dated <paramref name="timestamp"/> is refused at <paramref name="now"/>.</summary>
    public static bool IsRefused(DateTime timestamp, DateTime now) =>
        timestamp.ToUniversalTime() > now.ToUniversalTime() + Margin;

    /// <inheritdoc cref="IsRefused(DateTime, DateTime)"/>
    public static bool IsRefused(DateTimeOffset timestamp, DateTimeOffset now) => timestamp > now + Margin;

    /// <summary>Whether a reading dated <paramref name="mills"/> (Unix milliseconds) is refused at <paramref name="now"/>.</summary>
    public static bool IsRefused(long mills, DateTimeOffset now) =>
        mills > (now + Margin).ToUnixTimeMilliseconds();
}
