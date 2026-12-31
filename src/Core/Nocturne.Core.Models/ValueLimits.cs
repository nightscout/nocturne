namespace Nocturne.Core.Models;

/// <summary>
/// The largest magnitude a stored number can have and still describe a body, a pump or a loop. A V4
/// write refuses a number past its limit, and a reader takes a stored one past it as unknown
/// (<see cref="OrUnknown"/>), never as zero.
/// </summary>
/// <remarks>
/// Each limit is far above anything a real client sends, so that it only separates a number from a
/// fault: it is not a clinical check. The sign is a rule of the single field, since a loop reports
/// negative insulin on board and forecasts glucose below zero. The V1 to V3 writes store what they are
/// sent, as Nightscout does, so a stored number can be past its limit.
/// </remarks>
public static class ValueLimits
{
    /// <summary>
    /// Units of insulin: a dose, a rate per hour, a reservoir or insulin on board. The largest
    /// container a person doses from is a 1,500 U pen.
    /// </summary>
    public const double InsulinUnits = 2_000;

    /// <summary>Grams of carbohydrate, fat or protein, eaten, on board or in one portion of a food.</summary>
    public const double Grams = 10_000;

    /// <summary>Glucose in mg/dL, measured or forecast. A meter stops near 1,000.</summary>
    public const double GlucoseMgdl = 10_000;

    /// <summary>
    /// Change of glucose in mg/dL per minute. Sensors report under 20, and two readings half a minute
    /// apart at the two ends of a sensor's range give 720.
    /// </summary>
    public const double GlucoseMgdlPerMinute = 1_000;

    /// <summary>The factor a loop scales its settings by. Loops keep it between about 0.5 and 2.</summary>
    public const double SensitivityRatio = 1_000;

    /// <summary>A duration in minutes: a year. An open-ended one has no duration.</summary>
    public const double Minutes = 365 * 24 * 60;

    /// <summary>How long a carb entry absorbs, in minutes. Loop allows 10 hours at most.</summary>
    public const int AbsorptionMinutes = 2 * 24 * 60;

    /// <summary>How long insulin acts, in hours. A weekly insulin acts for about two weeks.</summary>
    public const double InsulinActionHours = 30 * 24;

    /// <summary>Steps in one record.</summary>
    public const int Steps = 1_000_000;

    /// <summary>
    /// An offset from UTC in minutes, either way. No place is more than 14 hours from it, and
    /// <see cref="DateTimeOffset"/> takes no more.
    /// </summary>
    public const int UtcOffsetMinutes = 14 * 60;

    /// <summary>
    /// Any other number, which has no scale of its own to be judged by, such as a battery voltage, a raw
    /// sensor count, a food's energy or a count of portions.
    /// </summary>
    public const double Unscaled = 1_000_000_000;

    /// <summary>Whether <paramref name="value"/> is a number of at most <paramref name="limit"/>, of either sign.</summary>
    public static bool IsWithin(double value, double limit) => Math.Abs(value) <= limit;

    /// <summary><paramref name="value"/>, or null when it is past <paramref name="limit"/> or is not a number.</summary>
    public static double? OrUnknown(this double? value, double limit) =>
        value is { } v && IsWithin(v, limit) ? v : null;

    /// <inheritdoc cref="OrUnknown(double?, double)"/>
    public static double? OrUnknown(this double value, double limit) => OrUnknown((double?)value, limit);

    /// <summary><paramref name="minutes"/> as an offset, or none when it is unknown or past <see cref="UtcOffsetMinutes"/>.</summary>
    public static TimeSpan UtcOffsetOf(int? minutes) =>
        minutes is >= -UtcOffsetMinutes and <= UtcOffsetMinutes and var known ? TimeSpan.FromMinutes(known) : TimeSpan.Zero;
}
