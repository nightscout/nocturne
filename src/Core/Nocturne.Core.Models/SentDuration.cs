namespace Nocturne.Core.Models;

/// <summary>The end a duration in minutes, as a treatment sends it, gives.</summary>
public static class SentDuration
{
    /// <summary>
    /// When <paramref name="minutes"/> from <paramref name="startMills"/> are over; a negative length is none. Null
    /// when no date can hold that: AAPS sends <c>Long.MAX_VALUE</c>, cut to 153722867280912 minutes, for a temporary
    /// target or an exercise that runs until it is ended.
    /// </summary>
    public static DateTime? EndOf(long startMills, double minutes)
    {
        var length = Math.Max(minutes, 0) * 60 * 1000;
        return length > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - startMills
            ? null
            : (startMills + (long)length).ToUtcDateTime();
    }

    /// <summary>Whether <paramref name="treatment"/> sent a length that ends at a date.</summary>
    public static bool Ends(Treatment treatment) =>
        treatment.Duration is > 0 and var minutes && EndOf(treatment.Mills, minutes) is not null;
}
