namespace Nocturne.Core.Models;

/// <summary>
/// How far ahead of the server a device's clock may run before a time it stamps is not believed.
/// </summary>
public static class DeviceClockSkew
{
    public const long ToleranceMs = 5 * 60 * 1000;

    public static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(ToleranceMs);

    /// <summary>The latest time a record stored by <paramref name="now"/> can truly carry.</summary>
    /// <remarks>
    /// A connector resumes from the newest stored record at or before it, never from the newest
    /// stored: a record dated further ahead was stamped by a clock that ran ahead, and resuming from
    /// it skips every real record between now and its date while each run reports success.
    /// The same bound ends every read of the newest record (the current value, the latest N) that
    /// names no upper bound of its own, so a record stamped hours ahead cannot pin itself as current.
    /// It stays stored, and a read that names a range covering its time returns it.
    /// </remarks>
    public static DateTime LatestCredible(DateTime now) => now + Tolerance;
}
