namespace Nocturne.Widget.Contracts.Live;

/// <summary>How long a hub waits before it connects again, and a failed read before the next. There is no last attempt.</summary>
public static class LiveRetry
{
    /// <summary>
    /// A connection that held this long starts the waits from the shortest again. A shorter one does not,
    /// so a server that accepts and drops connections is not asked every two seconds.
    /// </summary>
    public static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(60);

    private static readonly int[] LongestSeconds = [2, 5, 10, 30, 60];

    /// <summary>
    /// The wait after <paramref name="failures"/> failures in a row (1 or more). <paramref name="roll"/>, from
    /// 0 up to 1, spreads it over the upper half of its length, so that the clients of a server that
    /// comes back do not all arrive at once.
    /// </summary>
    public static TimeSpan Wait(int failures, double roll)
    {
        var longest = LongestSeconds[Math.Clamp(failures - 1, 0, LongestSeconds.Length - 1)];
        return TimeSpan.FromSeconds(longest * (0.5 + (0.5 * roll)));
    }
}
