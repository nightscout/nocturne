namespace Nocturne.Core.Models;

/// <summary>The end a length, as a treatment sends it, gives.</summary>
public static class SentDuration
{
    /// <summary>
    /// When <paramref name="treatment"/> is over by the length it sent; one with no length ends where it starts. Null
    /// when no date can hold the end: AAPS sends <c>Long.MAX_VALUE</c>, cut to 9007199254740991 milliseconds and
    /// 153722867280912 minutes, for a temporary target or an exercise that runs until it is ended.
    /// </summary>
    public static DateTime? EndOf(Treatment treatment) => EndAfter(treatment.Mills, treatment.LengthInMilliseconds);

    /// <summary>As <see cref="EndOf(Treatment)"/>, for a length in minutes; a negative one is none.</summary>
    public static DateTime? EndOf(long startMills, double minutes) =>
        EndAfter(startMills, (long)(Math.Max(minutes, 0) * 60 * 1000));

    /// <summary>Whether <paramref name="treatment"/> sent a length that ends at a date.</summary>
    public static bool Ends(Treatment treatment) =>
        treatment.LengthInMilliseconds > 0 && EndOf(treatment) is not null;

    /// <summary>
    /// Whether <paramref name="treatment"/> sent a length below zero, which Nightscout never finds running, where an
    /// override sent with none runs until the next one.
    /// </summary>
    public static bool IsNegative(Treatment treatment) =>
        treatment.LengthInMilliseconds == 0 && (treatment.DurationInMilliseconds < 0 || treatment.Duration < 0);

    private static DateTime? EndAfter(long startMills, long length) =>
        length > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - startMills
            ? null
            : (startMills + length).ToUtcDateTime();
}
